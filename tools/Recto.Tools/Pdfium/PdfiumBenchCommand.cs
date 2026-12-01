using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Recto.Tools.Bench;

namespace Recto.Tools.Pdfium;

/// <summary>
/// Times builds of pdfium.dll against each other on <see cref="Workload"/>'s steps. Each DLL gets its own copy of this
/// tool with it as pdfium.dll; the copies run in turn, in separate processes, round after round, so drift in clock
/// speed or background load spreads over all of them. Reports each step's median time per DLL.
/// </summary>
internal static class PdfiumBenchCommand
{
    private sealed record Sample(string Document, string Step, double Milliseconds, long? AllocatedBytes = null);

    public static async Task RunAsync(Options options)
    {
        var dlls = (options.List("dlls") ?? throw new ToolException("pdfium-bench needs --dlls <a.dll,b.dll,...>.")).Select(Path.GetFullPath).ToList();
        foreach (var dll in dlls.Where(d => !File.Exists(d))) throw new ToolException($"Can't find {dll}.");
        var names = dlls.Select(d => Path.GetFileNameWithoutExtension(d)).ToList();
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count) throw new ToolException("Give the DLLs different file names; they name the results.");
        int rounds = (int)options.Number("rounds", 5), iterations = (int)options.Number("iterations", 2);

        var documents = (await Documents.PrepareAsync()).Select(d => d.Path).ToList();
        if (options.String("docs") is { } folder)
        {
            if (!Directory.Exists(folder)) throw new ToolException($"Can't find the documents folder {folder}.");
            documents.AddRange(Directory.EnumerateFiles(folder, "*.pdf").Order(StringComparer.OrdinalIgnoreCase));
        }

        string root = Repo.Path("out", "pdfium-bench");
        string run = Path.Combine(root, DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(run);
        string list = Path.Combine(run, "documents.txt");
        await File.WriteAllLinesAsync(list, documents);

        // One copy of this tool per DLL, with that DLL as its pdfium.dll.
        var tools = new List<string>();
        for (int i = 0; i < dlls.Count; i++)
        {
            string copy = Path.Combine(root, "tools", names[i]);
            CopyFolder(AppContext.BaseDirectory, copy);
            File.Copy(dlls[i], Path.Combine(copy, "pdfium.dll"), overwrite: true);
            tools.Add(Path.Combine(copy, "Recto.Tools.exe"));
        }

        var samples = names.ToDictionary(n => n, _ => new List<Sample>());
        Console.WriteLine($"{documents.Count} documents, {dlls.Count} DLLs, {rounds} rounds of {iterations} timed runs each (after one warm-up).");
        for (int round = 0; round < rounds; round++)
        {
            // Turn the order each round, so no DLL always runs first after the previous one.
            for (int k = 0; k < dlls.Count; k++)
            {
                int i = (k + round) % dlls.Count;
                Console.WriteLine($"Round {round + 1}/{rounds}: {names[i]}");
                samples[names[i]].AddRange(await RunChildAsync(tools[i], list, iterations));
            }
        }

        Report(run, documents, names, samples);
    }

    private static async Task<List<Sample>> RunChildAsync(string exe, string list, int iterations)
    {
        var start = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in new[] { "pdfium-bench-run", "--docs", list, "--iterations", iterations.ToString(CultureInfo.InvariantCulture) })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new ToolException($"Couldn't start {exe}.");
        try { process.PriorityClass = ProcessPriorityClass.High; } catch (Exception) { }
        var stderr = process.StandardError.ReadToEndAsync();
        var samples = new List<Sample>();
        while (await process.StandardOutput.ReadLineAsync() is { } line)
        {
            if (line.StartsWith('{')) samples.Add(JsonSerializer.Deserialize<Sample>(line)!);
        }
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new ToolException($"{exe} failed with exit code {process.ExitCode}:\n{await stderr}");
        return samples;
    }

    /// <summary>The child process: runs the workload over each document, a warm-up and then the timed runs, one JSON line per step.</summary>
    public static async Task RunChildAsync(Options options)
    {
        var documents = await File.ReadAllLinesAsync(options.String("docs") ?? throw new ToolException("pdfium-bench-run needs --docs <list>."));
        int iterations = (int)options.Number("iterations", 2);
        string temp = Directory.CreateTempSubdirectory("recto-pdfium-bench-").FullName;
        try
        {
            foreach (string path in documents.Where(d => d.Length > 0))
            {
                for (int it = 0; it <= iterations; it++)
                {
                    using var session = new Workload.Session(path, temp);
                    foreach (var (step, run) in Workload.Steps)
                    {
                        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
                        var sw = Stopwatch.StartNew();
                        await run(session);
                        double elapsedMs = sw.Elapsed.TotalMilliseconds;
                        long allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
                        if (it > 0) Console.WriteLine(JsonSerializer.Serialize(new Sample(Path.GetFileName(path), step, elapsedMs, allocatedBytes)));
                    }
                }
            }
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private static void Report(string run, List<string> documents, List<string> names, Dictionary<string, List<Sample>> samples)
    {
        static double Median(IEnumerable<double> values)
        {
            var sorted = values.Order().ToArray();
            if (sorted.Length == 0) return double.NaN;
            return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
        }

        var csv = new StringBuilder("document,step,dll,median_ms,samples\n");
        var text = new StringBuilder();
        string header = $"{"document",-28} {"step",-16}" + string.Concat(names.Select(n => $" {Short(n, 22),22}"));
        text.AppendLine(header);
        // Per DLL, the sum over documents of each document's total, and the geometric mean of the ratios to the first DLL.
        var totals = names.ToDictionary(n => n, _ => 0.0);
        var logRatios = names.ToDictionary(n => n, _ => new List<double>());
        foreach (string document in documents.Select(d => Path.GetFileName(d)).Distinct())
        {
            var steps = Workload.Steps.Select(s => s.Name).Append("total");
            foreach (string step in steps)
            {
                var medians = names.ToDictionary(n => n, n => step == "total"
                    ? Workload.Steps.Sum(s => Median(samples[n].Where(x => x.Document == document && x.Step == s.Name).Select(x => x.Milliseconds)))
                    : Median(samples[n].Where(x => x.Document == document && x.Step == step).Select(x => x.Milliseconds)));
                double baseline = medians[names[0]];
                var line = new StringBuilder($"{Short(document, 28),-28} {step,-16}");
                foreach (string name in names)
                {
                    double ms = medians[name];
                    string cell = name == names[0] || baseline <= 0 ? $"{ms:F1} ms" : $"{ms:F1} ({(ms / baseline - 1) * 100:+0.0;-0.0}%)";
                    line.Append($" {cell,22}");
                    csv.Append(CultureInfo.InvariantCulture, $"\"{document}\",{step},{name},{ms:F3},{samples[name].Count(x => x.Document == document && (step == "total" || x.Step == step))}\n");
                    if (step == "total")
                    {
                        totals[name] += ms;
                        if (baseline > 0) logRatios[name].Add(Math.Log(ms / baseline));
                    }
                }
                if (step == "total" || medians.Values.Any(v => v >= 1)) text.AppendLine(line.ToString());
            }
            text.AppendLine();
        }
        text.Append($"{"all documents",-28} {"total",-16}");
        foreach (string name in names) text.Append($" {$"{totals[name]:F0} ms",22}");
        text.AppendLine();
        text.Append($"{"geometric mean",-28} {"vs first DLL",-16}");
        foreach (string name in names) text.Append($" {$"{(Math.Exp(logRatios[name].Average()) - 1) * 100:+0.0;-0.0}%",22}");
        text.AppendLine();

        File.WriteAllText(Path.Combine(run, "medians.csv"), csv.ToString());
        File.WriteAllText(Path.Combine(run, "report.txt"), text.ToString());
        File.WriteAllLines(Path.Combine(run, "samples.jsonl"), samples.SelectMany(kv => kv.Value.Select(s => JsonSerializer.Serialize(new { Dll = kv.Key, s.Document, s.Step, s.Milliseconds }))));
        Console.WriteLine();
        Console.Write(text);
        Console.WriteLine($"Results: {run}");
    }

    private static string Short(string s, int width) => s.Length <= width ? s : s[..(width - 1)] + "…";

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }
}
