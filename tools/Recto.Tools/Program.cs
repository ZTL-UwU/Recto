// Recto's developer tools. See docs/tools.md.
//
//   bench [options]          how fast PDF viewers show a document and how much memory they use, and how fast
//                            File Explorer thumbnail handlers make a thumbnail of it
//   chart <results.json>     redraws the chart of an earlier bench run
//   icon                     rebuilds the app icon files from tools/Recto.Tools/AppIcon
//   pgo-train                records a PGO profile with an instrumented pdfium.dll
//   pdfium-bench             times builds of pdfium.dll against each other
//   ci-bench                 headless paired base-vs-head benchmark for CI pull requests
using Recto.Tools;
using Recto.Tools.Bench;
using Recto.Tools.Pdfium;

const string Usage = """
    Usage: dotnet run --project tools/Recto.Tools -- <command> [options]

      bench   Times PDF viewers opening the benchmark documents and measures their memory, then times
              File Explorer thumbnail handlers (Recto's, Acrobat's, SumatraPDF's and PowerToys') making thumbnails of them.
              --viewer or --thumbnail to measure only that part.
              --apps Recto,Edge,Acrobat,Sumatra,PowerToys (also Firefox,Folio)   --runs 5   --warmup 1   --recto <exe>   --folio <exe>
              --pdf <files or folders>   --pdf-skip Firefox,Acrobat   --thumbnail-size 256   --close-running   --save-frames   --settle 5
              --timeout 60   --out <dir>
      chart   Redraws a bench chart: chart <results.json> [--apps Recto,Edge] [--out <png>]
      icon    Rebuilds src/Recto/Assets/AppIcon.* and the package logos from tools/Recto.Tools/AppIcon.
      pgo-train  Runs Recto's PDFium workload to record a PGO profile, with the instrumented pdfium.dll this tool
                 was built with (-p:RectoPdfiumDll=<path>). --corpus <folder> also goes once over the PDFs in it.
      pdfium-bench  Times builds of pdfium.dll against each other on Recto's workload, each in its own processes:
                 --dlls <a.dll,b.dll>   --docs <folder of extra PDFs>   --rounds 5   --iterations 2
      ci-bench  Paired A/B benchmark comparing base and head builds of Recto.Tools, Recto.Thumbnails.dll, and
                 Recto.exe (via in-app startup probe), writing results.json and a PR-ready summary.md:
                 --base <dir|exe>   --head <dir|exe>   --base-thumbnail <dll>   --head-thumbnail <dll>
                 --base-app <dir|exe>   --head-app <dir|exe>   --base-label <label>   --head-label <label>
                 --rounds 5   --iterations 2   --viewer-runs 5   --out <dir>

    See docs/tools.md.
    """;

try
{
    var command = args.FirstOrDefault();
    var options = new Options(args.Skip(1));
    Func<Options, Task>? run = command switch
    {
        "bench" => BenchCommand.RunAsync,
        "chart" => ChartCommand.RunAsync,
        "icon" => IconCommand.RunAsync,
        "pgo-train" => PgoTrainCommand.RunAsync,
        "pdfium-bench" => PdfiumBenchCommand.RunAsync,
        "pdfium-bench-run" => PdfiumBenchCommand.RunChildAsync,
        "ci-bench" => CiBenchCommand.RunAsync,
        "thumbnail-host" => ThumbnailHost.ServeAsync,
        _ => null,
    };
    if (run is null)
    {
        Console.Error.WriteLine(Usage);
        return command is null or "help" or "--help" or "-h" ? 0 : 2;
    }
    options.CheckKnown(command!);
    await run(options);
    return 0;
}
catch (ToolException e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
