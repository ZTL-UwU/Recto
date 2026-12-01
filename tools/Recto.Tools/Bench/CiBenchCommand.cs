using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Recto.Tools.Pdfium;

namespace Recto.Tools.Bench;

/// <summary>
/// Headless paired A/B benchmark for GitHub Actions pull requests. Runs a baseline and PR build of this tool
/// interleaved in alternating-order child processes on the same runner, measures Recto's PDF workload (time, managed
/// allocations, and process peak memory) and optionally the out-of-process File Explorer thumbnail handler and binary
/// sizes, then writes results.json and a PR-ready summary.md. Viewer UI benchmarking is intentionally omitted because
/// CI runners have no interactive desktop/DWM session.
/// </summary>
internal static class CiBenchCommand
{
    public const string CommentMarker = "<!-- recto-ci-bench -->";

    private sealed record WorkloadSample(string Document, string Step, double Milliseconds, long? AllocatedBytes = null);

    private sealed record ProcessMemorySample(ulong PeakWorkingSetBytes, ulong PeakCommitBytes);

    private sealed record SideRun(List<WorkloadSample> Samples, ProcessMemorySample? Memory);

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
        double? HeadColdMs);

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
        List<FileSizeComparison> BinarySizes);

    public static async Task RunAsync(Options options)
    {
        string baseExe = ResolveToolsExe(options.String("base") ?? throw new ToolException("ci-bench needs --base <dir|exe>."));
        string headExe = ResolveToolsExe(options.String("head") ?? throw new ToolException("ci-bench needs --head <dir|exe>."));
        string? baseThumb = options.String("base-thumbnail") is { } bt ? Path.GetFullPath(bt) : null;
        string? headThumb = options.String("head-thumbnail") is { } ht ? Path.GetFullPath(ht) : null;
        if ((baseThumb is null) != (headThumb is null))
            throw new ToolException("Pass both --base-thumbnail and --head-thumbnail, or neither.");
        if (baseThumb is not null && !File.Exists(baseThumb)) throw new ToolException($"Can't find {baseThumb}.");
        if (headThumb is not null && !File.Exists(headThumb)) throw new ToolException($"Can't find {headThumb}.");

        string baseLabel = options.String("base-label") ?? "base";
        string headLabel = options.String("head-label") ?? "head";
        int rounds = (int)options.Number("rounds", 5);
        int iterations = (int)options.Number("iterations", 2);
        int thumbRuns = (int)options.Number("thumbnail-runs", 5);
        int thumbWarmup = (int)options.Number("thumbnail-warmup", 1);
        int thumbSize = (int)options.Number("thumbnail-size", 256);
        double timeoutSeconds = options.Number("timeout", 60);
        if (rounds < 1) throw new ToolException("--rounds must be at least 1.");
        if (iterations < 1) throw new ToolException("--iterations must be at least 1.");
        if (thumbRuns < 1) throw new ToolException("--thumbnail-runs must be at least 1.");
        if (thumbSize is < 1 or > 10000) throw new ToolException("--thumbnail-size must be from 1 to 10000 pixels.");

        var documents = await Documents.PrepareAsync();
        var docPaths = documents.Select(d => d.Path).ToList();
        if (options.String("docs") is { } folder)
        {
            if (!Directory.Exists(folder)) throw new ToolException($"Can't find the documents folder {folder}.");
            foreach (string pdf in Directory.EnumerateFiles(folder, "*.pdf").Order(StringComparer.OrdinalIgnoreCase))
            {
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

        // 3. Binary sizes (zero-noise comparison).
        var binarySizes = MeasureBinarySizes(baseExe, headExe, baseThumb, headThumb);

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
    }

    private static string ResolveToolsExe(string path)
    {
        string full = Path.GetFullPath(path);
        if (Directory.Exists(full)) full = Path.Combine(full, "Recto.Tools.exe");
        if (!File.Exists(full)) throw new ToolException($"Can't find Recto.Tools.exe at {full}.");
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
                            throw new ToolException($"Thumbnail handler ({side}) failed on {doc.Id} ({label}): {result.Error}");
                        if (result.Cold && result.Ms is { } coldMs) cold[side].Add(coldMs);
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
                HeadColdMs: headCold);
        }).ToList();
    }

    private static List<FileSizeComparison> MeasureBinarySizes(string baseExe, string headExe, string? baseThumb, string? headThumb)
    {
        var list = new List<FileSizeComparison>();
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
                .Concat(baseSamples.Where(s => s.Document == document).Select(s => s.Step))
                .Concat(headSamples.Where(s => s.Document == document).Select(s => s.Step))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            double baseTotalMs = 0, headTotalMs = 0;
            double baseTotalAlloc = 0, headTotalAlloc = 0;
            int commonTimeSteps = 0, commonAllocSteps = 0;

            foreach (string step in seenSteps)
            {
                var b = baseSamples.Where(s => s.Document == document && s.Step == step).ToList();
                var h = headSamples.Where(s => s.Document == document && s.Step == step).ToList();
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

    private static string FormatMarkdown(CiBenchResults results, List<BenchDocument> documents)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CommentMarker);
        sb.AppendLine($"## Headless Benchmark (`{results.BaseLabel}` vs `{results.HeadLabel}`)");
        sb.AppendLine();

        // Compact overview table.
        sb.AppendLine("### Summary");
        sb.AppendLine();
        sb.AppendLine("| Benchmark | Base | Head | Delta |");
        sb.AppendLine("| --- | ---: | ---: | ---: |");

        foreach (var total in results.Workload.Where(s => s.Step == "total"))
        {
            string label = DocLabel(total.Document, documents);
            sb.AppendLine($"| Workload · {label} | {FormatMs(total.BaseMs)} | {FormatMs(total.HeadMs)} | {FormatMsDelta(total.BaseMs, total.HeadMs)} |");
        }
        if (results.OverallGeoMeanRatio is { } ratio)
        {
            double pct = (ratio - 1) * 100;
            sb.AppendLine(CultureInfo.InvariantCulture, $"| **Workload · geometric mean** | — | — | **{pct:+0.0;-0.0;0.0}%** |");
        }
        if (results.Thumbnails is { Count: > 0 } thumbs)
        {
            foreach (var t in thumbs)
                sb.AppendLine($"| Thumbnail ({results.ThumbnailSize} px) · {t.Document} | {FormatMs(t.BaseMs)} | {FormatMs(t.HeadMs)} | {FormatMsDelta(t.BaseMs, t.HeadMs)} |");
        }
        if (results.ProcessMemory.BasePeakWorkingSetMB is not null || results.ProcessMemory.HeadPeakWorkingSetMB is not null)
        {
            sb.AppendLine($"| Workload peak working set | {FormatMB(results.ProcessMemory.BasePeakWorkingSetMB)} | {FormatMB(results.ProcessMemory.HeadPeakWorkingSetMB)} | {FormatMBDelta(results.ProcessMemory.BasePeakWorkingSetMB, results.ProcessMemory.HeadPeakWorkingSetMB)} |");
        }
        foreach (var f in results.BinarySizes)
            sb.AppendLine($"| Binary size · `{f.Name}` | {FormatBytes(f.BaseBytes)} | {FormatBytes(f.HeadBytes)} | {FormatBytesDelta(f.BaseBytes, f.HeadBytes)} |");

        // Per-document workload breakdown.
        bool hasAlloc = results.Workload.Any(w => w.BaseAllocatedBytes is not null && w.HeadAllocatedBytes is not null);
        sb.AppendLine();
        sb.AppendLine("<details>");
        sb.AppendLine("<summary>Workload breakdown by document &amp; step</summary>");
        sb.AppendLine();
        foreach (var group in results.Workload.GroupBy(w => w.Document))
        {
            sb.AppendLine($"#### `{group.Key}` ({DocLabel(group.Key, documents)})");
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
            sb.AppendLine("#### Workload process memory (median across rounds)");
            sb.AppendLine();
            sb.AppendLine("| Metric | Base | Head | Delta |");
            sb.AppendLine("| --- | ---: | ---: | ---: |");
            sb.AppendLine($"| Peak working set | {FormatMB(results.ProcessMemory.BasePeakWorkingSetMB)} | {FormatMB(results.ProcessMemory.HeadPeakWorkingSetMB)} | {FormatMBDelta(results.ProcessMemory.BasePeakWorkingSetMB, results.ProcessMemory.HeadPeakWorkingSetMB)} |");
            sb.AppendLine($"| Peak commit | {FormatMB(results.ProcessMemory.BasePeakCommitMB)} | {FormatMB(results.ProcessMemory.HeadPeakCommitMB)} | {FormatMBDelta(results.ProcessMemory.BasePeakCommitMB, results.ProcessMemory.HeadPeakCommitMB)} |");
            sb.AppendLine();
        }
        sb.AppendLine("</details>");

        // Thumbnail handler details.
        if (results.Thumbnails is { Count: > 0 } thumbnails)
        {
            sb.AppendLine();
            sb.AppendLine("<details>");
            sb.AppendLine($"<summary>Thumbnail handler details ({results.ThumbnailSize} px, out-of-process COM)</summary>");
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
            var first = thumbnails[0];
            if (first.BaseColdMs is not null && first.HeadColdMs is not null)
            {
                sb.AppendLine();
                sb.AppendLine($"Cold host load (first thumbnail, un-warmed): base {FormatMs(first.BaseColdMs)}, head {FormatMs(first.HeadColdMs)}.");
            }
            sb.AppendLine();
            sb.AppendLine("</details>");
        }

        sb.AppendLine();
        string thumbNote = results.ThumbnailRuns is { } tr ? $", {tr} thumbnail runs" : "";
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"<sub>Runner: {results.Machine} · {results.Windows} · {results.Rounds} interleaved rounds × {results.Iterations} iterations{thumbNote}. Headless only (viewer UI benchmark requires a desktop/DWM session).</sub>");
        return sb.ToString();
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
