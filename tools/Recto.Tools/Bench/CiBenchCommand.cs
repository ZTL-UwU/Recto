using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Recto.Tools.Pdfium;

namespace Recto.Tools.Bench;

/// <summary>
/// Paired A/B benchmark for GitHub Actions pull requests. Runs baseline and PR builds interleaved in alternating-order
/// child processes on the same runner, measuring:
/// 1. Recto's headless PDF workload (time, managed allocations, and process peak memory)
/// 2. Optionally, the out-of-process File Explorer thumbnail handler (time, stream calls, bytes read)
/// 3. Optionally, the WinUI 3 viewer (<c>Recto.exe</c>) via its opt-in in-app <c>RECTO_BENCH_OUT</c> startup probe and
///    settled private working set (no <c>Windows.Graphics.Capture</c> required)
/// 4. Published binary sizes
/// Writes <c>results.json</c>, <c>samples.jsonl</c>, and a PR-ready <c>summary.md</c>.
/// </summary>
internal static class CiBenchCommand
{
    public const string CommentMarker = "<!-- recto-ci-bench -->";

    private sealed record WorkloadSample(string Document, string Step, double Milliseconds, long? AllocatedBytes = null);

    private sealed record ProcessMemorySample(ulong PeakWorkingSetBytes, ulong PeakCommitBytes);

    private sealed record SideRun(List<WorkloadSample> Samples, ProcessMemorySample? Memory);

    private sealed record ProbePayload(double MainMs, double? WindowMs, double PageMs);

    private sealed record ViewerProbeRun(
        double? MainMs,
        double? WindowMs,
        double? PageMs,
        double? MemoryMB,
        double? PeakMemoryMB,
        double? CommitMB,
        string? Error);

    private sealed record StepComparison(
        string Document,
        string Step,
        double? BaseMs,
        double? HeadMs,
        double? BaseAllocatedBytes,
        double? HeadAllocatedBytes);

    private sealed record MemoryComparison(
        double? BasePeakWorkingSetMB,
        double? HeadPeakWorkingSetMB,
        double? BasePeakCommitMB,
        double? HeadPeakCommitMB);

    private sealed record ThumbnailComparison(
        string Document,
        string DocumentName,
        double? BaseMs,
        double? HeadMs,
        double? BaseMinMs,
        double? BaseMaxMs,
        double? HeadMinMs,
        double? HeadMaxMs,
        double? BaseCpuMs,
        double? HeadCpuMs,
        double? BaseStreamCalls,
        double? HeadStreamCalls,
        double? BaseBytesRead,
        double? HeadBytesRead,
        double? BaseColdMs,
        double? HeadColdMs,
        int BaseFailed,
        int HeadFailed,
        string? BaseError,
        string? HeadError);

    private sealed record ViewerDocComparison(
        string Document,
        string DocumentName,
        int BaseSucceeded,
        int BaseRuns,
        int HeadSucceeded,
        int HeadRuns,
        double? BaseMainMs,
        double? HeadMainMs,
        double? BaseWindowMs,
        double? HeadWindowMs,
        double? BasePageMs,
        double? HeadPageMs,
        double? BaseMemoryMB,
        double? HeadMemoryMB,
        double? BasePeakMemoryMB,
        double? HeadPeakMemoryMB,
        double? BaseCommitMB,
        double? HeadCommitMB,
        string? BaseError,
        string? HeadError);

    private sealed record ViewerComparison(
        int Runs,
        double SettleSeconds,
        string? BaseError,
        string? HeadError,
        List<ViewerDocComparison> Documents);

    private sealed record FileSizeComparison(string Name, long BaseBytes, long HeadBytes);

    private sealed record CiBenchResults(
        DateTimeOffset Date,
        string Machine,
        string Windows,
        string BaseLabel,
        string HeadLabel,
        int Rounds,
        int Iterations,
        int? ThumbnailRuns,
        int? ThumbnailSize,
        double? OverallGeoMeanRatio,
        List<StepComparison> Workload,
        MemoryComparison ProcessMemory,
        List<ThumbnailComparison>? Thumbnails,
        ViewerComparison? Viewer,
        List<FileSizeComparison> BinarySizes);

    private static readonly JsonSerializerOptions JsonCaseInsensitive = new(JsonSerializerDefaults.Web);

    public static async Task RunAsync(Options options)
    {
        string baseExe = ResolveExe(options.String("base") ?? throw new ToolException("ci-bench needs --base <dir|exe>."), "Recto.Tools.exe");
        string headExe = ResolveExe(options.String("head") ?? throw new ToolException("ci-bench needs --head <dir|exe>."), "Recto.Tools.exe");

        string? baseThumb = options.String("base-thumbnail") is { } bt ? Path.GetFullPath(bt) : null;
        string? headThumb = options.String("head-thumbnail") is { } ht ? Path.GetFullPath(ht) : null;
        if ((baseThumb is null) != (headThumb is null))
            throw new ToolException("Pass both --base-thumbnail and --head-thumbnail, or neither.");
        if (baseThumb is not null && !File.Exists(baseThumb)) throw new ToolException($"Can't find {baseThumb}.");
        if (headThumb is not null && !File.Exists(headThumb)) throw new ToolException($"Can't find {headThumb}.");

        string? baseApp = options.String("base-app") is { } ba ? ResolveExe(ba, "Recto.exe") : null;
        string? headApp = options.String("head-app") is { } ha ? ResolveExe(ha, "Recto.exe") : null;
        if ((baseApp is null) != (headApp is null))
            throw new ToolException("Pass both --base-app and --head-app, or neither.");

        string baseLabel = options.String("base-label") ?? "base";
        string headLabel = options.String("head-label") ?? "head";
        int rounds = (int)options.Number("rounds", 5);
        int iterations = (int)options.Number("iterations", 2);
        int thumbRuns = (int)options.Number("thumbnail-runs", 5);
        int thumbWarmup = (int)options.Number("thumbnail-warmup", 1);
        int thumbSize = (int)options.Number("thumbnail-size", 256);
        int viewerRuns = (int)options.Number("viewer-runs", 5);
        int viewerWarmup = (int)options.Number("viewer-warmup", 1);
        double viewerSettle = options.Number("viewer-settle", 5);
        double viewerTimeout = options.Number("viewer-timeout", 20);
        double timeoutSeconds = options.Number("timeout", 60);
        if (rounds < 1) throw new ToolException("--rounds must be at least 1.");
        if (iterations < 1) throw new ToolException("--iterations must be at least 1.");
        if (thumbRuns < 1) throw new ToolException("--thumbnail-runs must be at least 1.");
        if (thumbSize is < 1 or > 10000) throw new ToolException("--thumbnail-size must be from 1 to 10000 pixels.");
        if (viewerRuns < 1) throw new ToolException("--viewer-runs must be at least 1.");

        var documents = await Documents.PrepareAsync();
        var docPaths = documents.Select(d => d.Path).ToList();
        if (options.String("docs") is { } folder)
        {
            if (!Directory.Exists(folder)) throw new ToolException($"Can't find the documents folder {folder}.");
            foreach (string pdf in Directory.EnumerateFiles(folder, "*.pdf").Order(StringComparer.OrdinalIgnoreCase))
            {
                // Workload samples only carry the file name, and the other phases key documents by Id.
                string fileName = Path.GetFileName(pdf);
                string id = Path.GetFileNameWithoutExtension(pdf);
                if (documents.Any(d => string.Equals(Path.GetFileName(d.Path), fileName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase)))
                    throw new ToolException($"{pdf} has the same name as another benchmark document; rename it.");
                docPaths.Add(pdf);
                documents.Add(new BenchDocument(Path.GetFileNameWithoutExtension(pdf), Path.GetFileName(pdf), 0, pdf));
            }
        }

        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string outDir = Path.GetFullPath(options.String("out") ?? Repo.Path("out", "ci-bench", stamp));
        Directory.CreateDirectory(outDir);
        string docListPath = Path.Combine(outDir, "documents.txt");
        await File.WriteAllLinesAsync(docListPath, docPaths);

        // 1. PDF engine workload: interleaved base and head processes, alternating who goes first each round.
        var sides = new (string Key, string Label, string Exe)[]
        {
            ("base", baseLabel, baseExe),
            ("head", headLabel, headExe),
        };
        var samples = new Dictionary<string, List<WorkloadSample>> { ["base"] = [], ["head"] = [] };
        var memories = new Dictionary<string, List<ProcessMemorySample>> { ["base"] = [], ["head"] = [] };

        Console.WriteLine($"Running headless workload: {docPaths.Count} documents, {rounds} interleaved rounds x {iterations} timed iterations (after 1 warm-up).");
        for (int round = 0; round < rounds; round++)
        {
            for (int k = 0; k < sides.Length; k++)
            {
                var side = sides[(k + round) % sides.Length];
                Console.WriteLine($"  Round {round + 1}/{rounds}: {side.Key} ({side.Label})");
                var run = await RunWorkloadChildAsync(side.Exe, docListPath, iterations);
                samples[side.Key].AddRange(run.Samples);
                if (run.Memory is { } mem) memories[side.Key].Add(mem);
            }
        }

        // 2. Out-of-process File Explorer thumbnail handler (optional, also headless & interleaved).
        List<ThumbnailComparison>? thumbnailComparisons = null;
        if (baseThumb is not null && headThumb is not null)
        {
            Console.WriteLine($"Running thumbnail handler benchmark at {thumbSize} px: {thumbRuns} interleaved rounds (after {thumbWarmup} warm-up).");
            thumbnailComparisons = MeasureThumbnails(baseThumb, headThumb, documents, thumbRuns, thumbWarmup, thumbSize, TimeSpan.FromSeconds(timeoutSeconds));
        }

        // 3. WinUI viewer startup + memory via opt-in in-app probe (optional, no screen capture required).
        ViewerComparison? viewerComparison = null;
        if (baseApp is not null && headApp is not null)
        {
            Console.WriteLine($"Running viewer startup probe: {documents.Count} documents, {viewerRuns} interleaved runs (after {viewerWarmup} warm-up).");
            viewerComparison = MeasureViewer(baseApp, headApp, documents, viewerRuns, viewerWarmup, viewerSettle, viewerTimeout);
        }

        // 4. Binary sizes (zero-noise comparison).
        var binarySizes = MeasureBinarySizes(baseExe, headExe, baseThumb, headThumb, baseApp, headApp);

        // Aggregate workload comparisons.
        var (stepComparisons, geoMeanRatio) = SummarizeWorkload(docPaths, samples["base"], samples["head"]);
        const double MB = 1 << 20;
        var memoryComparison = new MemoryComparison(
            Summary.Median(memories["base"].Select(m => (double?)(m.PeakWorkingSetBytes / MB))),
            Summary.Median(memories["head"].Select(m => (double?)(m.PeakWorkingSetBytes / MB))),
            Summary.Median(memories["base"].Select(m => (double?)(m.PeakCommitBytes / MB))),
            Summary.Median(memories["head"].Select(m => (double?)(m.PeakCommitBytes / MB))));

        var results = new CiBenchResults(
            Date: DateTimeOffset.UtcNow,
            Machine: BenchResults.DescribeMachine(),
            Windows: BenchResults.DescribeWindows(),
            BaseLabel: baseLabel,
            HeadLabel: headLabel,
            Rounds: rounds,
            Iterations: iterations,
            ThumbnailRuns: thumbnailComparisons is not null ? thumbRuns : null,
            ThumbnailSize: thumbnailComparisons is not null ? thumbSize : null,
            OverallGeoMeanRatio: geoMeanRatio,
            Workload: stepComparisons,
            ProcessMemory: memoryComparison,
            Thumbnails: thumbnailComparisons,
            Viewer: viewerComparison,
            BinarySizes: binarySizes);

        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        string jsonPath = Path.Combine(outDir, "results.json");
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(results, jsonOptions));
        File.WriteAllLines(Path.Combine(outDir, "samples.jsonl"),
            samples.SelectMany(kv => kv.Value.Select(s => JsonSerializer.Serialize(new { Side = kv.Key, s.Document, s.Step, s.Milliseconds, s.AllocatedBytes }))));

        string markdown = FormatMarkdown(results, documents);
        string summaryPath = Path.Combine(outDir, "summary.md");
        File.WriteAllText(summaryPath, markdown, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        Console.WriteLine();
        Console.WriteLine(markdown);
        Console.WriteLine($"Results: {jsonPath}");
        Console.WriteLine($"Summary: {summaryPath}");

        // Results are written first, so the summary still gets posted; the check then goes red.
        if (HeadFailures(results) is { Count: > 0 } failures)
            throw new ToolException("The head build failed where the base build didn't:\n  " + string.Join("\n  ", failures));
    }

    /// <summary>Viewer and thumbnail failures on head beyond base's: likely regressions rather than runner noise.</summary>
    private static List<string> HeadFailures(CiBenchResults results)
    {
        var list = new List<string>();
        if (results.Viewer is { } viewer)
        {
            if (viewer.HeadError is not null && viewer.BaseError is null)
                list.Add($"Viewer: {viewer.HeadError}");
            foreach (var d in viewer.Documents)
            {
                int headFailed = d.HeadRuns - d.HeadSucceeded, baseFailed = d.BaseRuns - d.BaseSucceeded;
                if (viewer.HeadError is null && headFailed > baseFailed)
                    list.Add($"Viewer `{d.Document}`: {headFailed} of {d.HeadRuns} runs failed ({d.HeadError})");
            }
        }
        foreach (var t in results.Thumbnails ?? [])
        {
            if (t.HeadFailed > t.BaseFailed)
                list.Add($"Thumbnail `{t.Document}`: {t.HeadFailed} runs failed ({t.HeadError})");
        }
        return list;
    }

    private static string ResolveExe(string path, string defaultExeName)
    {
        string full = Path.GetFullPath(path);
        if (Directory.Exists(full)) full = Path.Combine(full, defaultExeName);
        if (!File.Exists(full)) throw new ToolException($"Can't find {defaultExeName} at {full}.");
        return full;
    }

    private static async Task<SideRun> RunWorkloadChildAsync(string exe, string docListPath, int iterations)
    {
        var start = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string arg in new[] { "pdfium-bench-run", "--docs", docListPath, "--iterations", iterations.ToString(CultureInfo.InvariantCulture) })
            start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new ToolException($"Couldn't start {exe}.");
        try { process.PriorityClass = ProcessPriorityClass.High; } catch (Exception) { }
        var stderr = process.StandardError.ReadToEndAsync();
        var samples = new List<WorkloadSample>();
        while (await process.StandardOutput.ReadLineAsync() is { } line)
        {
            if (line.StartsWith('{') && JsonSerializer.Deserialize<WorkloadSample>(line) is { } sample)
                samples.Add(sample);
        }
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new ToolException($"{exe} failed with exit code {process.ExitCode}:\n{await stderr}");

        ProcessMemorySample? memory = null;
        var counters = new Native.PROCESS_MEMORY_COUNTERS_EX2 { cb = (uint)Marshal.SizeOf<Native.PROCESS_MEMORY_COUNTERS_EX2>() };
        if (Native.GetProcessMemoryInfo(process.Handle, ref counters, counters.cb))
            memory = new ProcessMemorySample((ulong)counters.PeakWorkingSetSize, (ulong)counters.PeakPagefileUsage);

        return new SideRun(samples, memory);
    }

    private static List<ThumbnailComparison> MeasureThumbnails(
        string baseDll, string headDll, List<BenchDocument> documents, int runs, int warmup, int size, TimeSpan timeout)
    {
        int init = Com.CoInitializeEx(0, Com.COINIT_MULTITHREADED);
        if (init == Com.RPC_E_CHANGED_MODE)
            throw new ToolException("The benchmark thread is single-threaded; it can't serve the thumbnail handlers' streams.");

        var baseHost = new ThumbnailHost(new Handler("base", baseDll, Handler.RectoClsid, null));
        var headHost = new ThumbnailHost(new Handler("head", headDll, Handler.RectoClsid, null));
        var hosts = new[] { baseHost, headHost };
        var recorded = documents.ToDictionary(d => d.Id, _ => (Base: new List<ThumbnailRun>(), Head: new List<ThumbnailRun>()));
        var cold = new Dictionary<string, List<double>> { ["base"] = [], ["head"] = [] };

        try
        {
            for (int run = 1 - warmup; run <= runs; run++)
            {
                string label = run <= 0 ? "warmup" : $"run {run}/{runs}";
                int turn = Math.Abs(run);
                foreach (var doc in documents)
                {
                    for (int k = 0; k < hosts.Length; k++)
                    {
                        var host = hosts[(k + turn) % hosts.Length];
                        string side = host.Handler.Name;
                        var result = host.Render(doc.Path, size, png: null, timeout);
                        if (result.Error is not null)
                            Console.WriteLine($"  thumbnail {side,-4}  {doc.Id,-6}  {label,-9}  {result.Error}");
                        else if (result.Cold && result.Ms is { } coldMs) cold[side].Add(coldMs);
                        if (run > 0)
                        {
                            if (side == "base") recorded[doc.Id].Base.Add(result);
                            else recorded[doc.Id].Head.Add(result);
                        }
                    }
                }
            }
        }
        finally
        {
            baseHost.Dispose();
            headHost.Dispose();
            if (init >= 0) Com.CoUninitialize();
        }

        double? baseCold = Summary.Median(cold["base"].Select(v => (double?)v));
        double? headCold = Summary.Median(cold["head"].Select(v => (double?)v));

        return documents.Select(doc =>
        {
            var b = ThumbnailSummary.Of("base", doc.Id, recorded[doc.Id].Base);
            var h = ThumbnailSummary.Of("head", doc.Id, recorded[doc.Id].Head);
            return new ThumbnailComparison(
                Document: doc.Id,
                DocumentName: doc.Name,
                BaseMs: b.Ms,
                HeadMs: h.Ms,
                BaseMinMs: b.MinMs,
                BaseMaxMs: b.MaxMs,
                HeadMinMs: h.MinMs,
                HeadMaxMs: h.MaxMs,
                BaseCpuMs: b.CpuMs,
                HeadCpuMs: h.CpuMs,
                BaseStreamCalls: b.StreamCalls,
                HeadStreamCalls: h.StreamCalls,
                BaseBytesRead: Summary.Median(recorded[doc.Id].Base.Where(r => r.Error is null).Select(r => (double?)r.BytesRead)),
                HeadBytesRead: Summary.Median(recorded[doc.Id].Head.Where(r => r.Error is null).Select(r => (double?)r.BytesRead)),
                BaseColdMs: baseCold,
                HeadColdMs: headCold,
                BaseFailed: b.Runs - b.Succeeded,
                HeadFailed: h.Runs - h.Succeeded,
                BaseError: recorded[doc.Id].Base.FirstOrDefault(r => r.Error is not null)?.Error,
                HeadError: recorded[doc.Id].Head.FirstOrDefault(r => r.Error is not null)?.Error);
        }).ToList();
    }

    private static ViewerComparison MeasureViewer(
        string baseExe, string headExe, List<BenchDocument> documents, int runs, int warmup, double settleSeconds, double timeoutSeconds)
    {
        string scratchRoot = Path.Combine(Path.GetTempPath(), $"recto-ci-viewer-{Environment.ProcessId}-{Guid.NewGuid():N}");
        string baseData = Path.Combine(scratchRoot, "base-data");
        string headData = Path.Combine(scratchRoot, "head-data");
        Directory.CreateDirectory(baseData);
        Directory.CreateDirectory(headData);

        var sides = new (string Key, string Exe, string DataDir)[]
        {
            ("base", baseExe, baseData),
            ("head", headExe, headData),
        };
        var recorded = documents.ToDictionary(d => d.Id, _ => (Base: new List<ViewerProbeRun>(), Head: new List<ViewerProbeRun>()));
        var skipError = new Dictionary<string, string?> { ["base"] = null, ["head"] = null };
        var attempts = new Dictionary<string, (int Succeeded, int Failed)> { ["base"] = (0, 0), ["head"] = (0, 0) };

        Native.timeBeginPeriod(1);
        try
        {
            for (int run = 1 - warmup; run <= runs; run++)
            {
                string label = run <= 0 ? "warmup" : $"run {run}/{runs}";
                int turn = Math.Abs(run);
                foreach (var doc in documents)
                {
                    for (int k = 0; k < sides.Length; k++)
                    {
                        var side = sides[(k + turn) % sides.Length];
                        if (skipError[side.Key] is not null) continue;

                        var result = RunViewerProbe(side.Exe, side.DataDir, scratchRoot, doc.Path, settleSeconds, timeoutSeconds, timeOnly: run <= 0);
                        var (succeeded, failed) = attempts[side.Key];
                        if (result.Error is not null)
                        {
                            Console.WriteLine($"  viewer {side.Key,-4}  {doc.Id,-6}  {label,-9}  {result.Error}");
                            failed++;
                            // A build without RECTO_BENCH_OUT (e.g. an older base), or where WinUI can't initialize,
                            // never succeeds: stop it after two launches rather than timing out on every run. A side
                            // that has succeeded before keeps going, so one slow launch doesn't drop it.
                            if (succeeded == 0 && failed >= 2)
                                skipError[side.Key] = $"stopped after {failed} failed launches: {result.Error}";
                        }
                        else
                        {
                            succeeded++;
                            string mem = result.MemoryMB is null ? "" : $"   mem {result.MemoryMB,5:N0} MB   peak {result.PeakMemoryMB,5:N0} MB";
                            Console.WriteLine($"  viewer {side.Key,-4}  {doc.Id,-6}  {label,-9}  main {result.MainMs,5:N0} ms   window {result.WindowMs,5:N0} ms   page {result.PageMs,5:N0} ms{mem}");
                        }
                        attempts[side.Key] = (succeeded, failed);

                        if (run > 0)
                        {
                            if (side.Key == "base") recorded[doc.Id].Base.Add(result);
                            else recorded[doc.Id].Head.Add(result);
                        }
                        Thread.Sleep(300);
                    }
                }
            }
        }
        finally
        {
            Native.timeEndPeriod(1);
            Files.DeleteDirectory(scratchRoot);
        }

        var docComparisons = documents.Select(doc =>
        {
            var bAll = recorded[doc.Id].Base;
            var hAll = recorded[doc.Id].Head;
            var bOk = bAll.Where(r => r.Error is null).ToList();
            var hOk = hAll.Where(r => r.Error is null).ToList();
            return new ViewerDocComparison(
                Document: doc.Id,
                DocumentName: doc.Name,
                BaseSucceeded: bOk.Count,
                BaseRuns: bAll.Count,
                HeadSucceeded: hOk.Count,
                HeadRuns: hAll.Count,
                BaseMainMs: Summary.Median(bOk.Select(r => r.MainMs)),
                HeadMainMs: Summary.Median(hOk.Select(r => r.MainMs)),
                BaseWindowMs: Summary.Median(bOk.Select(r => r.WindowMs)),
                HeadWindowMs: Summary.Median(hOk.Select(r => r.WindowMs)),
                BasePageMs: Summary.Median(bOk.Select(r => r.PageMs)),
                HeadPageMs: Summary.Median(hOk.Select(r => r.PageMs)),
                BaseMemoryMB: Summary.Median(bOk.Select(r => r.MemoryMB)),
                HeadMemoryMB: Summary.Median(hOk.Select(r => r.MemoryMB)),
                BasePeakMemoryMB: Summary.Median(bOk.Select(r => r.PeakMemoryMB)),
                HeadPeakMemoryMB: Summary.Median(hOk.Select(r => r.PeakMemoryMB)),
                BaseCommitMB: Summary.Median(bOk.Select(r => r.CommitMB)),
                HeadCommitMB: Summary.Median(hOk.Select(r => r.CommitMB)),
                BaseError: bAll.FirstOrDefault(r => r.Error is not null)?.Error,
                HeadError: hAll.FirstOrDefault(r => r.Error is not null)?.Error);
        }).ToList();

        return new ViewerComparison(runs, settleSeconds, skipError["base"], skipError["head"], docComparisons);
    }

    private static ViewerProbeRun RunViewerProbe(
        string exe, string dataDir, string scratchRoot, string pdfPath, double settleSeconds, double timeoutSeconds, bool timeOnly)
    {
        string probePath = Path.Combine(scratchRoot, $"probe-{Guid.NewGuid():N}.json");
        long launchFileTime = DateTime.UtcNow.ToFileTimeUtc() - TimeSpan.TicksPerSecond;
        long launchQpc = Stopwatch.GetTimestamp();

        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        };
        start.ArgumentList.Add(pdfPath);
        start.Environment["RECTO_DATA_FOLDER"] = dataDir;
        start.Environment["RECTO_BENCH_OUT"] = probePath;
        start.Environment["RECTO_BENCH_LAUNCH_QPC"] = launchQpc.ToString(CultureInfo.InvariantCulture);

        Process? process = null;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("no process started");
        }
        catch (Exception e)
        {
            return new ViewerProbeRun(null, null, null, null, null, null, $"launch failed: {e.Message}");
        }

        var tree = new ProcessTree(process.Id, launchFileTime, ["Recto"]);
        var memory = new MemorySampler();
        double ElapsedMs() => Stopwatch.GetElapsedTime(launchQpc).TotalMilliseconds;

        try
        {
            ProbePayload? payload = null;
            double lastTree = double.MinValue, lastMem = double.MinValue;
            while (ElapsedMs() < timeoutSeconds * 1000)
            {
                double now = ElapsedMs();
                if (now - lastTree >= 100)
                {
                    tree.Update();
                    lastTree = now;
                }
                if (now - lastMem >= 250)
                {
                    memory.Sample(tree);
                    lastMem = now;
                }

                // Checked before the probe file, so a probe written just before exiting is still read.
                bool exited = process.HasExited;
                if (File.Exists(probePath))
                {
                    var (read, error) = ReadProbe(probePath);
                    if (error is not null) return new ViewerProbeRun(null, null, null, null, null, null, error);
                    if (read is not null)
                    {
                        payload = read;
                        break;
                    }
                    // Couldn't open it yet (e.g. antivirus has it): try again on the next pass.
                }
                else if (exited)
                {
                    return new ViewerProbeRun(null, null, null, null, null, null, $"exited early (code {process.ExitCode})");
                }
                Thread.Sleep(5);
            }

            if (payload is null)
                return new ViewerProbeRun(null, null, null, null, null, null, $"timed out after {timeoutSeconds:0.#} s waiting for startup probe");

            if (timeOnly)
                return new ViewerProbeRun(payload.MainMs, payload.WindowMs, payload.PageMs, null, null, null, null);

            // Let sidebar thumbnails, text, and prefetching finish before reading settled memory (as Measurement.cs does).
            const int SampleMs = 250, StableMs = 2000;
            var recent = new Queue<ulong>();
            double settleEnd = ElapsedMs() + settleSeconds * 1000;
            MemoryTotals final;
            while (true)
            {
                tree.Update();
                final = memory.Sample(tree);
                recent.Enqueue(final.PrivateWorkingSet);
                if (recent.Count > StableMs / SampleMs + 1) recent.Dequeue();
                bool stable = recent.Count > StableMs / SampleMs && recent.Max() - recent.Min() <= Math.Max(2UL << 20, recent.Max() / 50);
                if (stable || ElapsedMs() >= settleEnd || process.HasExited) break;
                Thread.Sleep(SampleMs);
            }

            // Exited processes aren't sampled, so a crash while settling would otherwise read as 0 MB.
            if (process.HasExited)
                return new ViewerProbeRun(null, null, null, null, null, null, $"exited after page 1 (code {process.ExitCode})");
            if (final.Processes == 0)
                return new ViewerProbeRun(null, null, null, null, null, null, "no viewer process left to measure after page 1");

            const double MB = 1 << 20;
            return new ViewerProbeRun(
                payload.MainMs,
                payload.WindowMs,
                payload.PageMs,
                final.PrivateWorkingSet / MB,
                memory.PeakPrivateWorkingSet / MB,
                final.Commit / MB,
                null);
        }
        finally
        {
            StopProcessTree(process, tree);
            process.Dispose();
            try { if (File.Exists(probePath)) File.Delete(probePath); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Reads the probe file: no payload and no error means it couldn't be opened yet.</summary>
    private static (ProbePayload? Payload, string? Error) ReadProbe(string path)
    {
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, null); }

        try
        {
            return JsonSerializer.Deserialize<ProbePayload>(text, JsonCaseInsensitive) is { } payload
                ? (payload, null)
                : (null, "startup probe file was empty");
        }
        catch (JsonException e)
        {
            return (null, $"couldn't read startup probe: {e.Message}");
        }
    }

    private static void StopProcessTree(Process root, ProcessTree tree)
    {
        tree.Update();
        try
        {
            if (!root.HasExited) root.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
        foreach (int pid in tree.Pids)
        {
            if (pid == root.Id) continue;
            try
            {
                using var child = Process.GetProcessById(pid);
                if (!child.HasExited) child.Kill();
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }
        try { root.WaitForExit(TimeSpan.FromSeconds(10)); } catch (Exception) { }
    }

    private static List<FileSizeComparison> MeasureBinarySizes(
        string baseExe, string headExe, string? baseThumb, string? headThumb, string? baseApp, string? headApp)
    {
        var list = new List<FileSizeComparison>();
        if (baseApp is not null && headApp is not null)
            list.Add(new FileSizeComparison("Recto.exe", new FileInfo(baseApp).Length, new FileInfo(headApp).Length));
        if (baseThumb is not null && headThumb is not null)
            list.Add(new FileSizeComparison("Recto.Thumbnails.dll", new FileInfo(baseThumb).Length, new FileInfo(headThumb).Length));

        string basePdfium = Path.Combine(Path.GetDirectoryName(baseExe)!, "pdfium.dll");
        string headPdfium = Path.Combine(Path.GetDirectoryName(headExe)!, "pdfium.dll");
        if (File.Exists(basePdfium) && File.Exists(headPdfium))
            list.Add(new FileSizeComparison("pdfium.dll", new FileInfo(basePdfium).Length, new FileInfo(headPdfium).Length));

        return list;
    }

    private static (List<StepComparison> Steps, double? GeoMeanRatio) SummarizeWorkload(
        List<string> docPaths, List<WorkloadSample> baseSamples, List<WorkloadSample> headSamples)
    {
        var comparisons = new List<StepComparison>();
        var logRatios = new List<double>();
        var canonicalSteps = Workload.Steps.Select(s => s.Name).ToList();

        foreach (string document in docPaths.Select(Path.GetFileName).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var seenSteps = canonicalSteps
                .Concat(baseSamples.Where(s => SameDocument(s, document)).Select(s => s.Step))
                .Concat(headSamples.Where(s => SameDocument(s, document)).Select(s => s.Step))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            double baseTotalMs = 0, headTotalMs = 0;
            double baseTotalAlloc = 0, headTotalAlloc = 0;
            int commonTimeSteps = 0, commonAllocSteps = 0;

            foreach (string step in seenSteps)
            {
                var b = baseSamples.Where(s => SameDocument(s, document) && s.Step == step).ToList();
                var h = headSamples.Where(s => SameDocument(s, document) && s.Step == step).ToList();
                if (b.Count == 0 && h.Count == 0) continue;

                double? bMs = Summary.Median(b.Select(s => (double?)s.Milliseconds));
                double? hMs = Summary.Median(h.Select(s => (double?)s.Milliseconds));
                double? bAlloc = Summary.Median(b.Select(s => s.AllocatedBytes.HasValue ? (double?)s.AllocatedBytes.Value : null));
                double? hAlloc = Summary.Median(h.Select(s => s.AllocatedBytes.HasValue ? (double?)s.AllocatedBytes.Value : null));

                comparisons.Add(new StepComparison(document, step, bMs, hMs, bAlloc, hAlloc));

                if (bMs is not null && hMs is not null)
                {
                    baseTotalMs += bMs.Value;
                    headTotalMs += hMs.Value;
                    commonTimeSteps++;
                }
                if (bAlloc is not null && hAlloc is not null)
                {
                    baseTotalAlloc += bAlloc.Value;
                    headTotalAlloc += hAlloc.Value;
                    commonAllocSteps++;
                }
            }

            if (commonTimeSteps > 0)
            {
                comparisons.Add(new StepComparison(
                    document,
                    "total",
                    baseTotalMs,
                    headTotalMs,
                    commonAllocSteps > 0 ? baseTotalAlloc : null,
                    commonAllocSteps > 0 ? headTotalAlloc : null));
                if (baseTotalMs > 0 && headTotalMs > 0)
                    logRatios.Add(Math.Log(headTotalMs / baseTotalMs));
            }
        }

        double? geoMean = logRatios.Count > 0 ? Math.Exp(logRatios.Average()) : null;
        return (comparisons, geoMean);
    }

    private static bool SameDocument(WorkloadSample sample, string fileName) =>
        string.Equals(sample.Document, fileName, StringComparison.OrdinalIgnoreCase);

    private static string FormatMarkdown(CiBenchResults results, List<BenchDocument> documents)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CommentMarker);
        sb.AppendLine($"### Benchmark (`{results.BaseLabel}` → `{results.HeadLabel}`)");
        sb.AppendLine();
        if (HeadFailures(results) is { Count: > 0 } headFailures)
        {
            sb.AppendLine("> [!CAUTION]");
            sb.AppendLine("> The head build failed where the base build didn't:");
            foreach (string failure in headFailures)
                sb.AppendLine($"> - {failure}");
            sb.AppendLine();
        }
        sb.AppendLine("| Metric | Base | Head | Delta |");
        sb.AppendLine("| --- | ---: | ---: | ---: |");

        if (results.Viewer is { } viewer && viewer.Documents.Any(d => d.BasePageMs is not null || d.HeadPageMs is not null))
        {
            foreach (var v in viewer.Documents)
                sb.AppendLine($"| Viewer page 1 (`{v.Document}`) | {FormatMs(v.BasePageMs)} | {FormatMs(v.HeadPageMs)} | {FormatMsDelta(v.BasePageMs, v.HeadPageMs)} |");
            foreach (var v in viewer.Documents)
                sb.AppendLine($"| Viewer memory (`{v.Document}`) | {FormatMB(v.BaseMemoryMB)} | {FormatMB(v.HeadMemoryMB)} | {FormatMBDelta(v.BaseMemoryMB, v.HeadMemoryMB)} |");
        }
        foreach (var total in results.Workload.Where(s => s.Step == "total"))
        {
            string id = DocId(total.Document, documents);
            sb.AppendLine($"| Workload (`{id}`) | {FormatMs(total.BaseMs)} | {FormatMs(total.HeadMs)} | {FormatMsDelta(total.BaseMs, total.HeadMs)} |");
        }
        if (results.OverallGeoMeanRatio is { } ratio)
        {
            double pct = (ratio - 1) * 100;
            sb.AppendLine(CultureInfo.InvariantCulture, $"| **Workload (geomean)** | — | — | **{pct:+0.0;-0.0;0.0}%** |");
        }
        if (results.Thumbnails is { Count: > 0 } thumbs)
        {
            foreach (var t in thumbs)
                sb.AppendLine($"| Thumbnail (`{t.Document}`) | {FormatMs(t.BaseMs)} | {FormatMs(t.HeadMs)} | {FormatMsDelta(t.BaseMs, t.HeadMs)} |");
        }
        if (results.ProcessMemory.BasePeakWorkingSetMB is not null || results.ProcessMemory.HeadPeakWorkingSetMB is not null)
        {
            sb.AppendLine($"| Workload peak memory | {FormatMB(results.ProcessMemory.BasePeakWorkingSetMB)} | {FormatMB(results.ProcessMemory.HeadPeakWorkingSetMB)} | {FormatMBDelta(results.ProcessMemory.BasePeakWorkingSetMB, results.ProcessMemory.HeadPeakWorkingSetMB)} |");
        }
        foreach (var f in results.BinarySizes)
            sb.AppendLine($"| Size: `{f.Name}` | {FormatBytes(f.BaseBytes)} | {FormatBytes(f.HeadBytes)} | {FormatBytesDelta(f.BaseBytes, f.HeadBytes)} |");

        // Viewer details.
        if (results.Viewer is { } vDetails)
        {
            sb.AppendLine();
            sb.AppendLine("<details>");
            sb.AppendLine("<summary>Viewer details</summary>");
            sb.AppendLine();
            var notes = new List<string>();
            if (vDetails.BaseError is not null) notes.Add($"`base` {vDetails.BaseError}");
            if (vDetails.HeadError is not null) notes.Add($"`head` {vDetails.HeadError}");
            foreach (var d in vDetails.Documents)
            {
                if (d.BaseSucceeded < d.BaseRuns)
                    notes.Add($"`base` `{d.Document}`: {d.BaseRuns - d.BaseSucceeded} of {d.BaseRuns} runs failed ({d.BaseError})");
                if (d.HeadSucceeded < d.HeadRuns)
                    notes.Add($"`head` `{d.Document}`: {d.HeadRuns - d.HeadSucceeded} of {d.HeadRuns} runs failed ({d.HeadError})");
            }
            foreach (string note in notes)
                sb.AppendLine($"> {note}<br>");
            if (notes.Count > 0)
                sb.AppendLine();

            if (vDetails.Documents.Any(d => d.BasePageMs is not null || d.HeadPageMs is not null))
            {
                foreach (var d in vDetails.Documents)
                {
                    sb.AppendLine($"**`{d.Document}`** ({d.DocumentName})");
                    sb.AppendLine();
                    sb.AppendLine("| Metric | Base | Head | Delta |");
                    sb.AppendLine("| --- | ---: | ---: | ---: |");
                    sb.AppendLine($"| Main | {FormatMs(d.BaseMainMs)} | {FormatMs(d.HeadMainMs)} | {FormatMsDelta(d.BaseMainMs, d.HeadMainMs)} |");
                    sb.AppendLine($"| Window | {FormatMs(d.BaseWindowMs)} | {FormatMs(d.HeadWindowMs)} | {FormatMsDelta(d.BaseWindowMs, d.HeadWindowMs)} |");
                    sb.AppendLine($"| Page 1 | {FormatMs(d.BasePageMs)} | {FormatMs(d.HeadPageMs)} | {FormatMsDelta(d.BasePageMs, d.HeadPageMs)} |");
                    sb.AppendLine($"| Memory | {FormatMB(d.BaseMemoryMB)} | {FormatMB(d.HeadMemoryMB)} | {FormatMBDelta(d.BaseMemoryMB, d.HeadMemoryMB)} |");
                    sb.AppendLine($"| Peak | {FormatMB(d.BasePeakMemoryMB)} | {FormatMB(d.HeadPeakMemoryMB)} | {FormatMBDelta(d.BasePeakMemoryMB, d.HeadPeakMemoryMB)} |");
                    sb.AppendLine($"| Commit | {FormatMB(d.BaseCommitMB)} | {FormatMB(d.HeadCommitMB)} | {FormatMBDelta(d.BaseCommitMB, d.HeadCommitMB)} |");
                    sb.AppendLine();
                }
            }
            sb.AppendLine("</details>");
        }

        // Workload details.
        bool hasAlloc = results.Workload.Any(w => w.BaseAllocatedBytes is not null && w.HeadAllocatedBytes is not null);
        sb.AppendLine();
        sb.AppendLine("<details>");
        sb.AppendLine("<summary>Workload details</summary>");
        sb.AppendLine();
        foreach (var group in results.Workload.GroupBy(w => w.Document))
        {
            sb.AppendLine($"**`{group.Key}`** ({DocLabel(group.Key, documents)})");
            sb.AppendLine();
            if (hasAlloc)
            {
                sb.AppendLine("| Step | Base | Head | Δ Time | Base Alloc | Head Alloc | Δ Alloc |");
                sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: |");
            }
            else
            {
                sb.AppendLine("| Step | Base | Head | Δ Time |");
                sb.AppendLine("| --- | ---: | ---: | ---: |");
            }

            foreach (var row in group)
            {
                bool total = row.Step == "total";
                string step = total ? "**total**" : $"`{row.Step}`";
                string bTime = total ? $"**{FormatMs(row.BaseMs)}**" : FormatMs(row.BaseMs);
                string hTime = total ? $"**{FormatMs(row.HeadMs)}**" : FormatMs(row.HeadMs);
                string dTime = total ? $"**{FormatMsDelta(row.BaseMs, row.HeadMs)}**" : FormatMsDelta(row.BaseMs, row.HeadMs);
                if (hasAlloc)
                {
                    string bAlloc = total ? $"**{FormatBytes(row.BaseAllocatedBytes)}**" : FormatBytes(row.BaseAllocatedBytes);
                    string hAlloc = total ? $"**{FormatBytes(row.HeadAllocatedBytes)}**" : FormatBytes(row.HeadAllocatedBytes);
                    string dAlloc = total ? $"**{FormatBytesDelta(row.BaseAllocatedBytes, row.HeadAllocatedBytes)}**" : FormatBytesDelta(row.BaseAllocatedBytes, row.HeadAllocatedBytes);
                    sb.AppendLine($"| {step} | {bTime} | {hTime} | {dTime} | {bAlloc} | {hAlloc} | {dAlloc} |");
                }
                else
                {
                    sb.AppendLine($"| {step} | {bTime} | {hTime} | {dTime} |");
                }
            }
            sb.AppendLine();
        }

        if (results.ProcessMemory.BasePeakCommitMB is not null || results.ProcessMemory.HeadPeakCommitMB is not null)
        {
            sb.AppendLine("**Process memory**");
            sb.AppendLine();
            sb.AppendLine("| Metric | Base | Head | Delta |");
            sb.AppendLine("| --- | ---: | ---: | ---: |");
            sb.AppendLine($"| Peak working set | {FormatMB(results.ProcessMemory.BasePeakWorkingSetMB)} | {FormatMB(results.ProcessMemory.HeadPeakWorkingSetMB)} | {FormatMBDelta(results.ProcessMemory.BasePeakWorkingSetMB, results.ProcessMemory.HeadPeakWorkingSetMB)} |");
            sb.AppendLine($"| Peak commit | {FormatMB(results.ProcessMemory.BasePeakCommitMB)} | {FormatMB(results.ProcessMemory.HeadPeakCommitMB)} | {FormatMBDelta(results.ProcessMemory.BasePeakCommitMB, results.ProcessMemory.HeadPeakCommitMB)} |");
            sb.AppendLine();
        }
        sb.AppendLine("</details>");

        // Thumbnail details.
        if (results.Thumbnails is { Count: > 0 } thumbnails)
        {
            sb.AppendLine();
            sb.AppendLine("<details>");
            sb.AppendLine($"<summary>Thumbnail details ({results.ThumbnailSize} px)</summary>");
            sb.AppendLine();
            sb.AppendLine("| Document | Base | Head | Δ Time | Stream calls | Read |");
            sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: |");
            foreach (var t in thumbnails)
            {
                string calls = FormatCountPair(t.BaseStreamCalls, t.HeadStreamCalls);
                string read = t.BaseBytesRead is not null && t.HeadBytesRead is not null
                    ? $"{FormatBytes(t.BaseBytesRead)} → {FormatBytes(t.HeadBytesRead)}"
                    : "—";
                sb.AppendLine($"| `{t.Document}` | {FormatMs(t.BaseMs)} | {FormatMs(t.HeadMs)} | {FormatMsDelta(t.BaseMs, t.HeadMs)} | {calls} | {read} |");
            }
            foreach (var t in thumbnails)
            {
                if (t.BaseFailed > 0) sb.AppendLine().AppendLine($"`base` `{t.Document}`: {t.BaseFailed} runs failed ({t.BaseError}).");
                if (t.HeadFailed > 0) sb.AppendLine().AppendLine($"`head` `{t.Document}`: {t.HeadFailed} runs failed ({t.HeadError}).");
            }
            var first = thumbnails[0];
            if (first.BaseColdMs is not null && first.HeadColdMs is not null)
            {
                sb.AppendLine();
                sb.AppendLine($"Cold load: base {FormatMs(first.BaseColdMs)}, head {FormatMs(first.HeadColdMs)}.");
            }
            sb.AppendLine();
            sb.AppendLine("</details>");
        }

        sb.AppendLine();
        var parts = new List<string> { $"{results.Rounds}×{results.Iterations} workload" };
        if (results.ThumbnailRuns is { } tr) parts.Add($"{tr} thumbnail");
        if (results.Viewer is { } vr) parts.Add($"{vr.Runs} viewer");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"<sub>{results.Machine} · {results.Windows} · {string.Join(", ", parts)} runs</sub>");
        return sb.ToString();
    }

    private static string DocId(string fileName, List<BenchDocument> documents)
    {
        var match = documents.FirstOrDefault(d => string.Equals(Path.GetFileName(d.Path), fileName, StringComparison.OrdinalIgnoreCase));
        return match?.Id ?? Path.GetFileNameWithoutExtension(fileName);
    }

    private static string DocLabel(string fileName, List<BenchDocument> documents)
    {
        var match = documents.FirstOrDefault(d => string.Equals(Path.GetFileName(d.Path), fileName, StringComparison.OrdinalIgnoreCase));
        return match?.Name ?? fileName;
    }

    private static string FormatMs(double? ms) =>
        ms is null ? "—" : string.Format(CultureInfo.InvariantCulture, "{0:N1} ms", ms.Value);

    private static string FormatMsDelta(double? baseline, double? head)
    {
        if (baseline is null || head is null) return "—";
        double diff = head.Value - baseline.Value;
        if (baseline.Value < 1.0) return string.Format(CultureInfo.InvariantCulture, "{0:+0.0;-0.0;0.0} ms", diff);
        double pct = diff / baseline.Value * 100;
        return string.Format(CultureInfo.InvariantCulture, "{0:+0.0;-0.0;0.0} ms ({1:+0.0;-0.0;0.0}%)", diff, pct);
    }

    private static string FormatMB(double? mb) =>
        mb is null ? "—" : string.Format(CultureInfo.InvariantCulture, "{0:N1} MB", mb.Value);

    private static string FormatMBDelta(double? baseline, double? head)
    {
        if (baseline is null || head is null) return "—";
        double diff = head.Value - baseline.Value;
        if (baseline.Value <= 0) return string.Format(CultureInfo.InvariantCulture, "{0:+0.0;-0.0;0.0} MB", diff);
        double pct = diff / baseline.Value * 100;
        return string.Format(CultureInfo.InvariantCulture, "{0:+0.0;-0.0;0.0} MB ({1:+0.0;-0.0;0.0}%)", diff, pct);
    }

    private static string FormatBytes(double? bytes)
    {
        if (bytes is null) return "—";
        double abs = Math.Abs(bytes.Value);
        if (abs >= 1 << 20) return string.Format(CultureInfo.InvariantCulture, "{0:N2} MB", bytes.Value / (1 << 20));
        if (abs >= 1 << 10) return string.Format(CultureInfo.InvariantCulture, "{0:N1} KB", bytes.Value / (1 << 10));
        return string.Format(CultureInfo.InvariantCulture, "{0:N0} B", bytes.Value);
    }

    private static string FormatBytesDelta(double? baseline, double? head)
    {
        if (baseline is null || head is null) return "—";
        double diff = head.Value - baseline.Value;
        string signed = FormatSignedBytes(diff);
        if (baseline.Value <= 0) return signed;
        double pct = diff / baseline.Value * 100;
        return string.Format(CultureInfo.InvariantCulture, "{0} ({1:+0.0;-0.0;0.0}%)", signed, pct);
    }

    private static string FormatSignedBytes(double diff)
    {
        string sign = diff > 0 ? "+" : diff < 0 ? "-" : "";
        double abs = Math.Abs(diff);
        if (abs >= 1 << 20) return string.Format(CultureInfo.InvariantCulture, "{0}{1:N2} MB", sign, abs / (1 << 20));
        if (abs >= 1 << 10) return string.Format(CultureInfo.InvariantCulture, "{0}{1:N1} KB", sign, abs / (1 << 10));
        return string.Format(CultureInfo.InvariantCulture, "{0}{1:N0} B", sign, abs);
    }

    private static string FormatCountPair(double? baseline, double? head)
    {
        if (baseline is null || head is null) return "—";
        long b = (long)Math.Round(baseline.Value), h = (long)Math.Round(head.Value);
        long diff = h - b;
        return diff == 0
            ? string.Format(CultureInfo.InvariantCulture, "{0:N0} → {1:N0}", b, h)
            : string.Format(CultureInfo.InvariantCulture, "{0:N0} → {1:N0} ({2:+0;-0;0})", b, h, diff);
    }
}
