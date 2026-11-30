using System.Diagnostics;
using Recto.Tools.Bench;
using Recto.Tools.Pdfium;

namespace Recto.Tools;

/// <summary>
/// Exercises an instrumented pdfium.dll so LLVM can record a PGO profile. It runs Recto's workload
/// (<see cref="Workload"/>, through the app's own PDF code) on the benchmark documents, or with <c>--corpus</c>, goes
/// once over a folder of varied PDFs instead (tools/pdfium/train.ps1 passes PDFium's own test files, and weighs that
/// profile less when merging). Code that never runs in training is optimized as cold, for size, so the corpus keeps
/// fonts, filters and drawing the benchmark documents don't have from being slowed down; the workload decides what's
/// hot. The DLL is the one next to this tool: build it with -p:RectoPdfiumDll.
/// </summary>
internal static class PgoTrainCommand
{
    /// <summary>Runs of the workload over each benchmark document. They outweigh the corpus, which runs once.</summary>
    private const int Repeats = 3;

    public static async Task RunAsync(Options options)
    {
        // With --corpus, only the corpus: train.ps1 records it in a process of its own, to weigh it less when merging.
        string? corpus = options.String("corpus");
        if (corpus is not null && !Directory.Exists(corpus)) throw new ToolException($"Can't find the corpus folder {corpus}.");
        string dll = Path.Combine(AppContext.BaseDirectory, "pdfium.dll");
        if (!File.Exists(dll)) throw new ToolException($"No pdfium.dll next to {AppContext.BaseDirectory}; build Recto.Tools with -p:RectoPdfiumDll=<instrumented pdfium.dll>.");
        Console.WriteLine($"Training PGO profile with {dll}...");

        string temp = Directory.CreateTempSubdirectory("recto-pgo-").FullName;
        try
        {
            var sw = Stopwatch.StartNew();
            if (corpus is null)
            {
                foreach (var document in await Documents.PrepareAsync())
                {
                    for (int i = 0; i < Repeats; i++)
                    {
                        using var session = new Workload.Session(document.Path, temp);
                        foreach (var (_, run) in Workload.Steps) await run(session);
                    }
                }
                Console.WriteLine($"Recto's workload: {sw.Elapsed.TotalSeconds:F1}s.");
            }
            else
            {
                var (opened, failed) = await CorpusAsync(corpus, temp);
                Console.WriteLine($"Corpus: {opened} PDFs opened, {failed} didn't, in {sw.Elapsed.TotalSeconds:F1}s.");
                if (opened == 0) throw new ToolException($"No PDF in {corpus} opened.");
            }
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    /// <summary>Each PDF once: open, its first pages shown, read and thumbnailed, printed, annotated and saved.</summary>
    private static async Task<(int Opened, int Failed)> CorpusAsync(string folder, string temp)
    {
        var files = Directory.EnumerateFiles(folder, "*.pdf", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();
        int opened = 0, failed = 0;
        foreach (string file in files)
        {
            using var session = new Workload.Session(file, temp);
            try
            {
                await Workload.Steps[0].Run(session);
            }
            catch (Exception)
            {
                // Broken, encrypted or empty files are part of the corpus; opening them is the training.
                failed++;
                continue;
            }
            opened++;
            try
            {
                var document = session.Document;
                for (int i = 0; i < Math.Min(2, document.PageCount); i++)
                {
                    // A few files have pages that take minutes; the render is cut short rather than the training.
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await Workload.RenderAsync(session, i, 1, 0, token: timeout.Token);
                    await Workload.RenderAsync(session, i, 150 / Math.Max(1, document.PageSizes[i].Height), 0, priority: Recto.Pdf.WorkPriority.Background);
                    await document.GetPageTextAsync(i);
                }
                // Printed at 72 DPI: the corpus is there for what code runs, not how often.
                await Workload.PrintAsync(session, 72);
                foreach (var name in (string[])["edit+save", "shell-thumbnail"])
                    await Workload.Steps.First(s => s.Name == name).Run(session);
            }
            catch (Exception)
            {
                // A page that can't be drawn or saved still trained what ran before it.
            }
        }
        return (opened, failed);
    }
}
