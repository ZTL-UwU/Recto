# Building

Requires Windows 11 and the .NET 10 SDK. Publishing also needs Visual Studio's C++ build tools ("Desktop development with C++", plus the ARM64 tools for ARM64), which Native AOT links with.

```powershell
dotnet build src/Recto/Recto.csproj -c Release
src\Recto\bin\Release\net10.0-windows10.0.26100.0\win-x64\Recto.exe [file.pdf]
dotnet test tests/Recto.Tests
dotnet publish src/Recto/Recto.csproj -c Release -o out\win-x64   # Native AOT, as CI ships
```

For ARM64, add `-p:Platform=ARM64` (plus `-r win-arm64` when publishing). CI (`.github/workflows/build.yml`) publishes both architectures, verifies the bundled `pdfium.dll`, `Recto.pri` and license files, and runs the tests.

The tests build the UI-free code (`src/Recto/Pdf`, `Services/LaunchPolicy.cs`, the thumbnail handler in `src/Recto.Thumbnails`) against the real PDFium and generate their own PDFs.

The app is unpackaged and self-contained: it bundles .NET and the Windows App SDK 2.7 runtime. It references only the WinUI and Foundation components, not the `Microsoft.WindowsAppSDK` meta-package (whose AI/ML parts add ~60 MB). `dotnet publish` compiles it with Native AOT, which trims the output and can't JIT, so test a published build after adding reflection-based code; classes that WinUI holds on to (items, controls) must be `partial`.

`pdfium.dll` comes from Recto's own PGO + ThinLTO + `-O3` PDFium build (SSE4.2 on x64, cross-compiled for ARM64), pinned in `build/Pdfium.props` and downloaded automatically into `out/pdfium/` by `build/Pdfium.targets` (`tools/pdfium/fetch.ps1`) and checked against the SHA-256s pinned there (the build fails if they're missing). Pass `-p:RectoPdfiumDll=<path>` (or set `RECTO_PDFIUM_DLL`) to build against a local `pdfium.dll`. The **Build PDFium** workflow (`.github/workflows/pdfium.yml`) checks daily for new Chromium Stable PDFium branches, builds and publishes both architectures, and opens a PR updating `build/Pdfium.props` and `licenses/PDFium/` (or run it manually for a specific branch, or locally via `tools/pdfium/build.ps1`; see [PDFium builds](tools.md#pdfium-builds) for how it trains the profile and how to compare builds). A manual run won't replace an existing release's files unless you tick **overwrite_release**, since that breaks every build pinned to the old hashes. With a `PDFIUM_PR_TOKEN` secret (a token that can write contents and pull requests), the bump PR runs CI like any other; without it, the workflow dispatches the **Build** workflow on the PR branch instead.

To try a build as your PDF app, measure performance or rebuild the icon, see [Tools](tools.md). For the Store package, see [Packaging](packaging.md).

## Source layout

| Path | Purpose |
| --- | --- |
| `src/Recto/Pdf` | PDFium interop, the single-threaded work queue, and the document model |
| `src/Recto/Controls/DocumentView.cs` | Virtualized, zoomable page surface (pages laid out at 100%; ScrollViewer zoom is the zoom level), selection, links, annotation flyouts; `DocumentView.Drawing.cs` has the drawing and text tools |
| `src/Recto/Controls/PageView.cs` | One page: bitmap, zoomed-in tiles, highlight overlay |
| `src/Recto/MainWindow.xaml` | Title bar, sidebar, start page |
| `src/Recto/Printing`, `PrintDialog.xaml` | Print dialog, page layout on sheets (unit tested), printers and GDI print jobs |
| `src/Recto/Services` | Persisted state, the language, the Windows print dialog, single-instance handoff, link and attachment policy |
| `src/Recto/Strings` | The text of the UI, one `Resources.resw` per language ([Translations](#translations)) |
| `src/Recto/Package.appxmanifest`, `Assets/Package` | MSIX manifest and logos |
| `src/Recto/Program.cs` | Entry point; forwards files to a running instance |
| `src/Recto.Thumbnails` | File Explorer thumbnail handler (Native AOT COM DLL, MSIX, installer and dev builds) |
| `tests/Recto.Tests` | xUnit tests |
| `tools` | Developer tools: build-and-try script, benchmark, icon build ([Tools](tools.md)) |
| `LICENSE`, `licenses/`, `THIRD-PARTY-NOTICES.md` | License texts, copied into the build output |

## Translations

Every piece of text the UI shows is in `src/Recto/Strings/en-US/Resources.resw`, with a copy per language (`fr-FR`, `zh-CN`). XAML elements get theirs with `x:Uid="Name"`, from keys such as `Name.Text` or `Name.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name`; code asks with `Strings.Get("Key")`, `Strings.Format("Key", values)` or, for a count, `Strings.Count("Key", n)`, which picks `Key_One` or `Key_Other`. Name the key in the call itself, not through a variable or a table, so the tests can check it. Add new text to every language's file: the tests (`LocalizationTests`) fail on a key that's missing from one, unused, or whose `{0}` placeholders differ.

Windows picks the closest language to the user's, falling back to English, unless one is chosen in Settings; Recto applies that choice at startup (`Services/Languages.cs`). To add a language, copy the `en-US` folder under its tag, translate it, set its `LanguageTag` to that tag, and add it to `Languages.Available`, the `PluralRule` its plurals follow in `Strings.Count`, and `Package.appxmanifest`.
