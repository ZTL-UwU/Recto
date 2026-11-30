<#
.SYNOPSIS
  Records a PGO profile by running Recto.Tools' pgo-train workload with an instrumented pdfium.dll.

.DESCRIPTION
  Builds Recto.Tools against -Dll (so the app's PDF code and thumbnail handler load it), runs pgo-train over Recto's
  benchmark documents and the PDFs in -Corpus, merges the raw profiles into -Output and reports how much of the DLL
  ran. Run it on the architecture the DLL is for: tools/pdfium/build.ps1 calls it for x64, and the Build PDFium
  workflow runs it on a Windows on Arm runner for ARM64.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$Dll,
    [Parameter(Mandatory)] [string]$Corpus,
    [Parameter(Mandatory)] [string]$LlvmProfdata,
    [Parameter(Mandatory)] [string]$Output
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$Dll = (Resolve-Path $Dll).Path
$Corpus = (Resolve-Path $Corpus).Path
$LlvmProfdata = (Resolve-Path $LlvmProfdata).Path
$Output = [IO.Path]::GetFullPath($Output)

$profDir = Join-Path ([IO.Path]::GetTempPath()) "recto-pgo-profiles-$PID"
if (Test-Path $profDir) { Remove-Item -Recurse -Force $profDir }
New-Item -ItemType Directory -Force -Path $profDir | Out-Null

Push-Location $repoRoot
try {
    # Built against the instrumented DLL, so Recto's own PDF code and its thumbnail handler both load it.
    & dotnet build tools/Recto.Tools/Recto.Tools.csproj -c Release -p:RectoPdfiumDll="$Dll" | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Building Recto.Tools failed" }

    # Recto's workload and the corpus, each recorded by its own process into its own profile.
    $parts = [ordered]@{ workload = @(); corpus = @("--corpus", $Corpus) }
    $totals = @{}
    foreach ($part in $parts.Keys) {
        $dir = Join-Path $profDir $part
        New-Item -ItemType Directory -Force -Path $dir | Out-Null
        $env:LLVM_PROFILE_FILE = Join-Path $dir "pdfium-%p.profraw"
        try {
            $trainArgs = $parts[$part]
            & dotnet run --project tools/Recto.Tools/Recto.Tools.csproj -c Release --no-build -- pgo-train @trainArgs | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "pgo-train ($part) failed" }
        }
        finally {
            Remove-Item Env:LLVM_PROFILE_FILE -ErrorAction SilentlyContinue
        }
        $raws = @(Get-ChildItem $dir -Filter "*.profraw")
        if ($raws.Count -eq 0) { throw "pgo-train ($part) produced no .profraw files." }
        & $LlvmProfdata merge -output="$dir.profdata" ($raws | ForEach-Object { $_.FullName })
        if ($LASTEXITCODE -ne 0) { throw "llvm-profdata merge ($part) failed" }
        $summary = & $LlvmProfdata show "$dir.profdata"
        $totals[$part] = [double](($summary | Select-String 'Total count: (\d+)').Matches[0].Groups[1].Value)
    }

    # The corpus is there so its code isn't cold; what's hot is up to Recto's workload. A few of PDFium's test files
    # loop billions of times (huge images, say), so the workload is weighed to ten times the corpus's counts.
    $weight = [Math]::Max(1.0, [Math]::Ceiling(10 * $totals.corpus / [Math]::Max(1.0, $totals.workload)))
    Write-Host ("Counts: workload {0:N0}, corpus {1:N0}; weighing the workload x{2}" -f $totals.workload, $totals.corpus, $weight)
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Output) | Out-Null
    & $LlvmProfdata merge -output="$Output" -weighted-input="$weight,$(Join-Path $profDir 'workload.profdata')" -weighted-input="1,$(Join-Path $profDir 'corpus.profdata')"
    if ($LASTEXITCODE -ne 0) { throw "llvm-profdata merge failed" }
    Write-Host ("Merged PGO profile: {0} ({1:F1} KB)" -f $Output, ((Get-Item $Output).Length / 1KB))

    # How much of pdfium.dll the training ran. Functions that never ran are optimized as cold code, for size.
    $summary = & $LlvmProfdata show $Output
    if ($LASTEXITCODE -ne 0) { throw "llvm-profdata show failed" }
    $total = [int](($summary | Select-String 'Total functions: (\d+)').Matches[0].Groups[1].Value)
    $covered = @(& $LlvmProfdata show --covered $Output | Where-Object { $_ }).Count
    if ($LASTEXITCODE -ne 0) { throw "llvm-profdata show --covered failed" }
    $line = "PGO profile $(Split-Path -Leaf $Output): {0:N0} of {1:N0} functions ran in training ({2:P1})." -f $covered, $total, ($covered / [Math]::Max(1, $total))
    Write-Host $line
    if ($env:GITHUB_STEP_SUMMARY) { $line >> $env:GITHUB_STEP_SUMMARY }
}
finally {
    Pop-Location
    Remove-Item -Recurse -Force $profDir -ErrorAction SilentlyContinue
}
