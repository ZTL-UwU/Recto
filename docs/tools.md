# Tools

Scripts for working on Recto, in `tools/`. They need what [building](building.md) does, plus Microsoft Edge, which renders the benchmark chart and the icon. They work from any checkout, including git worktrees, and act on the checkout they're in.

| Command | What it does |
| --- | --- |
| `tools\dev.ps1` | Builds this checkout, registers it as a PDF app and starts it |
| `tools\installer\build.ps1` | Builds the Inno Setup Windows installer (`x64` or `arm64`) |
| `tools\check-build.ps1 <folder or .msix>` | Checks a published build or Store package for the binaries and license texts it ships with (`-Arch` also checks the binaries are built for it); CI and the installer script run it |
| `dotnet run --project tools/Recto.Tools -- bench` | Measures Recto and other PDF viewers, and File Explorer thumbnail handlers |
| `dotnet run --project tools/Recto.Tools -- chart <results.json>` | Redraws a benchmark chart |
| `dotnet run --project tools/Recto.Tools -- icon` | Rebuilds the app icon files |
| `dotnet run --project tools/Recto.Tools -- pdfium-bench --dlls <a.dll,b.dll>` | Times builds of `pdfium.dll` against each other |
| `dotnet run --project tools/Recto.Tools -- ci-bench --base <dir> --head <dir>` | Headless paired base-vs-head benchmark (used in CI PR comments) |
| `tools\pdfium\build.ps1 -Arch x64\|arm64` | Builds Recto's custom PGO + ThinLTO + `-O3` `pdfium.dll` |
| `tools\pdfium\train.ps1` | Records a PGO profile with an instrumented `pdfium.dll` (`build.ps1` runs it) |

## Trying a build

```powershell
tools\dev.ps1                         # build (Release, Native AOT, as CI ships), register and start
tools\dev.ps1 a.pdf b.pdf             # ...and open files
tools\dev.ps1 -Configuration Debug    # faster JIT build
tools\dev.ps1 -NoLaunch               # build and register only
tools\dev.ps1 -SetDefault             # also open Settings to make it the default PDF app
tools\dev.ps1 -List                   # every registered build
tools\dev.ps1 -Unregister             # remove this checkout's registration (-All: every one)
```

Each checkout is registered under its own name, "Recto Dev (*branch*)" (or its folder, if it's on no branch), so builds from several worktrees can be installed at once: right-click a PDF in File Explorer, then **Open with** to pick one. Each build runs as its own instance, so opening a file with one never lands in another's window; About shows the branch and commit a build came from. Registration is per user and needs no admin rights. Every run renames the registered builds after their checkouts' current branches, and removes the registrations of deleted checkouts and, if `gh` is installed, of branches whose pull request was merged or closed; building one of those again registers it again. Builds share settings and recent files with an installed Recto.

The script also builds the File Explorer thumbnail handler (with Native AOT, even for Debug) and registers it for the file type of every registered build. As with the Store build, Explorer only uses it while one of them is the default PDF app, so add `-SetDefault` to see thumbnails. The handler's COM class is shared by every checkout, so thumbnails come from whichever build was registered last. Dev builds register it under a CLSID of their own, so they don't touch an installed Recto's. Explorer keeps showing thumbnails it already cached; clear them in Disk Cleanup (Thumbnails) to see a change. The script closes the COM surrogate holding the handler before building, as it locks the files.

If PowerShell refuses to run scripts, use `pwsh tools\dev.ps1` (PowerShell 7) or `powershell -ExecutionPolicy Bypass -File tools\dev.ps1`.

## Benchmark

```powershell
dotnet run --project tools/Recto.Tools -- bench
dotnet run --project tools/Recto.Tools -- bench --viewer --apps Recto,Edge --runs 10
dotnet run --project tools/Recto.Tools -- bench --thumbnail    # only the thumbnail handlers; opens no windows
```

It publishes this checkout's Recto to `out\bench\recto`, and its File Explorer thumbnail handler (`src/Recto.Thumbnails`) with the `pdfium.dll` it loads to `out\bench\thumbnails\<runtime>`. The handler is built for the architecture of the benchmark's own process, which hosts it, rather than for Windows' as Recto is: they differ when an x64 dotnet runs on ARM64 Windows. It measures them against whichever of Microsoft Edge, Adobe Acrobat, SumatraPDF and PowerToys are installed (and Firefox and [Folio](https://github.com/Dethon/folio) when `--apps` names them), on two documents generated into `out\bench\documents`: two pages of text, and 1,000 pages whose first page is a topographic map (a 15-megapixel image under some 140,000 contour line segments), the rest text with photos and charts.

`--pdf` measures PDFs of your own too, after those two: files, or folders whose PDFs it takes. Each is copied to `out\bench\documents\extra\<hash>\` with the magenta band added to page 1 (see below), as a small incremental update: the original bytes, then a copy of page 1's object with two more content streams, one before the page's own and one after it that draws the band last, and an xref section for them. So viewers load the same document plus one page object; the copy is made again when the original changes. `--pdf-skip` names apps not to run on them, such as a viewer that can't open one, which would otherwise wait `--timeout` seconds every run; the chart says they were skipped.

```powershell
dotnet run --project tools/Recto.Tools -- bench --viewer --pdf $HOME\Downloads\undying-dusk-pdf-only
```

The viewers (Recto, Edge, Firefox, Acrobat, SumatraPDF, Folio) are measured first:

- **Page**: time from starting the viewer to page 1 on screen. Page 1 of each document has a magenta band across the top, drawn last; the benchmark watches the viewer's windows with Windows.Graphics.Capture until the band appears, and takes the time DWM composed that frame. The machine can be used during a run, though that adds noise.
- **Memory**: private working set (Task Manager's Memory column) summed over the viewer's processes once the viewer has finished loading: when the total has stayed within 2% for 2 seconds, or 5 seconds after the page appears, whichever is first. Also recorded: the peak, and commit (private bytes).

Each viewer is closed between runs, and every viewer/document pair gets a warm-up run first (timed, not recorded), so the numbers are warm starts. With the defaults, a run of Recto, Edge, Acrobat and SumatraPDF takes about 5 minutes. Viewers take turns, to spread out noise. Edge runs with a blank temporary profile: not signed in, no extensions, and no background downloads, which otherwise change its results from one session to the next. Firefox does too, with prefs that skip its first-run pages, turn off telemetry, experiments, safe browsing downloads and update checks, and keep it from offering to restore the session or start in troubleshoot mode after being closed by force; it shows PDFs with its built-in viewer, PDF.js. Recto and SumatraPDF get temporary settings too, so none of them touches yours, and none reopens a document on the page it was last left on. Folio keeps no settings or reading history, so it needs none. (Recto takes its settings folder from the `RECTO_DATA_FOLDER` environment variable.) Each viewer's window is kept in front until the page shows, without taking the focus, as Windows would otherwise open it behind the app you're using. Runs still go ahead while the screen is locked, but viewers are slower then (Recto by about 70% when tested), so the benchmark warns if it notices. Recto, Acrobat and SumatraPDF would hand the file to a copy that's already running, so the benchmark stops if one is; `--close-running` closes them instead (losing unsaved work).

Then the thumbnail handlers (Recto's, Acrobat's, SumatraPDF's and PowerToys') make a `--thumbnail-size` thumbnail of each document, taking turns, with the same runs and warm-up. The others' PDF thumbnails don't have to be turned on, as the benchmark loads each handler from its DLL: `PdfPreview.dll` next to `SumatraPDF.exe` (installed copies only, not the portable one), `PowerToys.FileExplorerDllExporter.dll` from PowerToys 0.102 (`PowerToys.PdfThumbnailProviderCpp.dll` before), and Acrobat's `PDFShell64.dll` in `Common Files\Adobe\Acrobat\ActiveX`. That one does have to be installed, though: Acrobat installs it when its preference **Enable PDF thumbnail previews in Windows Explorer** (Preferences > General) is turned on. Each handler is loaded into a host process of its own, as Explorer loads it into a COM surrogate, and reads the PDF through a stream that lives in the benchmark's process, so every call on the stream is a round trip between processes, as it is from Explorer. Acrobat's is the exception: it's an IExtractImage, the API before IThumbnailProvider, which Explorer gives the file's path and which reads the file itself. Hosts stay up between thumbnails, as the surrogate does while Explorer keeps asking.

- **Thumbnail**: time from creating the handler to getting the bitmap, as Explorer does for each file. A host's first thumbnail also loads the handler, so it's left out of the medians and reported separately; a host that times out is started again, and its first thumbnail is too.
- **CPU**: user and kernel time of the host and every process it started, from a job object. Windows counts it in scheduler ticks (about 16 ms), so small values are rough.
- **Processes**: processes started for the thumbnail. PowerToys' handler copies the file to a temporary folder and starts an exe that renders it with Windows.Data.Pdf, then reads back a BMP; Acrobat's starts Acrobat (two processes) for each thumbnail, and fits the page in a square bitmap; Recto's renders in the host with PDFium, and SumatraPDF's with MuPDF.
- **Stream calls** and **Read**: calls on the stream, and the bytes they read. None for Acrobat's, which has no stream.

Results go to `out\bench\<date-time>\`: `runs.csv` (every viewer run), `thumbnails.csv` (every thumbnail), `thumbnails\` (each handler's thumbnail of each document, to check what was measured), `results.json` (medians) and `chart.png`. The chart leaves Folio out unless `--apps` names it; its results are still in the summary and the other files. To update the README chart, redraw it from a run, picking the apps to show:

```powershell
dotnet run --project tools/Recto.Tools -- chart out\bench\<date-time>\results.json --apps Recto,Edge,Acrobat,Sumatra,PowerToys --out .github\assets\benchmark.png
```

| Option | Default | |
| --- | --- | --- |
| `--viewer` | | Measure only the viewers |
| `--thumbnail` | | Measure only the thumbnail handlers; both, without either |
| `--apps` | Recto,Edge,Acrobat,Sumatra,PowerToys | Viewers and thumbnail handlers to measure; Recto, Acrobat and Sumatra are both. Firefox and Folio are only measured when named here (Folio also when `--folio` is given) |
| `--runs` | 5 | Recorded runs per app and document |
| `--warmup` | 1 | Unrecorded runs first |
| `--recto <exe>` | | Measure this Recto build instead of publishing one, and the `Recto.Thumbnails.dll` next to it if there is one |
| `--folio <exe>` | | Folio's `folio.exe`; giving it also measures Folio without `--apps` naming it. Without this, the benchmark uses the one its installer put in `%LOCALAPPDATA%\Programs\Folio` (or wherever it was installed), or the newest portable `Downloads\folio-windows-x64*` folder, and skips Folio if there's neither. Only a `folio.exe` with `pdfium.dll` next to it counts, as other apps called Folio install to the same folder |
| `--pdf <files or folders>` | | Also measure these PDFs (a folder's `*.pdf`), comma separated |
| `--pdf-skip <apps>` | | Apps not to run on the `--pdf` documents, as viewers or thumbnail handlers |
| `--thumbnail-size` | 256 | Thumbnail size in pixels to ask for; 256 is what Explorer's Large icons view uses |
| `--close-running` | | Close running viewers instead of stopping |
| `--save-frames` | | Save the frame each run detected the page in, to check what was measured |
| `--settle` | 5 | Most seconds to wait for memory to settle after the page appears |
| `--timeout` | 60 | Seconds to wait for the page, or for a thumbnail before restarting the handler's host |
| `--cooldown` | 0.5 | Seconds between runs |
| `--fraction` | 0.01 | Share of a window the band must cover; low enough for a page at fit-page zoom, high enough that a thumbnail doesn't count |
| `--out <dir>` | `out\bench\<date-time>` | Where results go |

## PDFium builds

`tools\pdfium\build.ps1` builds `pdfium.dll` with profile-guided optimization: an instrumented build runs a training workload, and the profile it records steers the optimized build. Code that never runs in training is optimized as cold, for size, so the training has to cover what documents use, not just what's fast to check. `tools\pdfium\train.ps1` builds Recto.Tools against the instrumented DLL and runs `pgo-train`, which goes through Recto's own PDF code and thumbnail handler (`tools/Recto.Tools/Pdfium/Workload.cs`): opening, scrolling, zoomed tiles, thumbnails, rotation, dark mode, text and search, printing through GDI, annotating and saving. It runs that over the benchmark documents, then once over PDFium's own test files (some 700 of them, from `testing/resources`), for fonts, filters and drawing the benchmark documents don't have. It reports how many of the DLL's functions ran.

A profile only fits the architecture it was recorded on, so the **Build PDFium** workflow cross-compiles an instrumented ARM64 DLL (`build.ps1 -InstrumentOnly`), trains it on a Windows on Arm runner and builds the ARM64 release from that profile. That chain runs alongside the x64 build, on its own runners.

The workflow's first and last jobs are scripts too, so you can see what a run would do without starting one. `tools\pdfium\resolve.ps1` picks the branch and decides whether the run builds, publishes the release and opens the bump PR: `pwsh tools/pdfium/resolve.ps1 -Scheduled` shows what the daily run would do. `tools\pdfium\publish.ps1` writes the checksums, publishes the release (`-Release`) and updates the pin; without `-PullRequest` it leaves the pin changes in your working tree instead of opening the PR.

To compare builds, for instance after changing the training or the build flags:

```
dotnet run --project tools/Recto.Tools -c Release -- pdfium-bench --dlls out\old\pdfium.dll,out\new\pdfium.dll --docs <folder of PDFs>
```

Each DLL gets its own copy of Recto.Tools in `out\pdfium-bench\tools`, and the copies take turns, each run in its own process, so a change in clock speed or background load hits them all alike. Each run goes over every document once to warm up, then times each step of the workload; the report gives each step's median per DLL, against the first DLL. Give the DLLs different file names, which label the results. The benchmark documents are always included, but the profile was trained on them, so also pass `--docs` with PDFs of your own to see how the build does on documents it hasn't seen. Results go to `out\pdfium-bench\<date-time>\`.

| Option | Default | |
| --- | --- | --- |
| `--dlls` | | The `pdfium.dll` builds to compare, the first being the baseline |
| `--docs <folder>` | | More PDFs to time, besides the benchmark documents |
| `--rounds` | 5 | Processes per DLL |
| `--iterations` | 2 | Timed runs per document in each process, after the warm-up |

## CI benchmark

`.github/workflows/bench.yml` builds base and head in parallel (tools, thumbnail handler, and Native AOT `Recto.exe`), then runs `ci-bench` on a single runner with interleaved alternating-order processes to cancel out VM noise, and posts (or updates) a PR comment with the results. Head is the PR's merge commit and base is its first parent, so the comparison holds only the PR's changes even after the base branch moves. Failures on head that base doesn't have (a viewer that doesn't start or crashes, a thumbnail that fails) are flagged at the top of the comment and fail the check:

- **Viewer startup & memory** (`Recto.exe`): uses an opt-in in-app WinUI probe (`RECTO_BENCH_OUT`, no `Windows.Graphics.Capture` required) to record launch → `Main`, launch → first window frame, launch → page 1's frame, plus settled private working set, peak working set, and commit. The frame marks are taken as WinUI starts rendering the frame (`CompositionTarget.Rendering`), slightly before it's on screen.
- **PDF workload** (`tools/Recto.Tools/Pdfium/Workload.cs`): wall time and managed allocations per step on the generated benchmark documents (`short.pdf` and `heavy.pdf`), plus median process peak working set and commit.
- **Thumbnail handler** (`src/Recto.Thumbnails`): out-of-process COM rendering time, stream call count, bytes read, and cold host load time.
- **Binary sizes**: `Recto.exe`, `Recto.Thumbnails.dll`, and `pdfium.dll`.

To run it locally against two built folders:

```powershell
dotnet run --project tools/Recto.Tools -c Release -- ci-bench --base <base-tools-dir> --head <head-tools-dir> --base-thumbnail <base-dll> --head-thumbnail <head-dll> --base-app <base-recto.exe> --head-app <head-recto.exe>
```

Results go to `out\ci-bench\<date-time>\` (or `--out <dir>`): `results.json`, `samples.jsonl` and `summary.md`.

## App icon

The icon is drawn in `tools/Recto.Tools/AppIcon` at three levels of detail: `AppIcon-full.svg`, `AppIcon-medium.svg` (thicker text lines, for 32 to 48 px) and `AppIcon-small.svg` (no text lines, for 24 px and below). After editing them, run

```powershell
dotnet run --project tools/Recto.Tools -- icon
```

to rebuild `src/Recto/Assets/AppIcon.png`, `AppIcon.ico` and the MSIX logos in `src/Recto/Assets/Package`. `out\icon-preview.png` shows every size of the .ico on a light and a dark background.
