<#
.SYNOPSIS
  Builds Recto's custom PGO + ThinLTO + -O3 pdfium.dll for win-x64 (SSE4.2) or win-arm64.

.DESCRIPTION
  Syncs upstream PDFium at -Branch (default from build/Pdfium.props), applies Windows shared-library
  and optimization patches, runs 2-phase PGO, verifies the output PE machine header, and packages
  pdfium-win-<arch>.zip + licenses.

  On x64 it records the profile itself, with tools/pdfium/train.ps1 (Recto.Tools' pgo-train workload
  plus PDFium's test files). A profile has to be recorded on the architecture it's for, so for ARM64:
  build with -InstrumentOnly, which stages the instrumented DLL, llvm-profdata and the corpus in
  <OutDir>\pgo-train-win-arm64; run train.ps1 with them on ARM64; then build with -PgoDataPath.
  -PgoDataPath also skips training on x64.
#>
[CmdletBinding()]
param(
    [string]$Branch = "",
    # A commit of -Branch to build instead of its head, so builds on different machines match.
    [string]$Revision = "",
    [string]$Version = "",
    [Parameter(Mandatory)] [ValidateSet("x64", "arm64")] [string]$Arch,
    [string]$WorkDir = "",
    [string]$OutDir = "",
    [string]$PgoDataPath = "",
    [switch]$InstrumentOnly,
    [switch]$SkipSync
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$propsXml = [xml](Get-Content (Join-Path $repoRoot "build\Pdfium.props"))
if (-not $Branch) { $Branch = $propsXml.Project.PropertyGroup.RectoPdfiumBranch }
if (-not $Version) { $Version = $propsXml.Project.PropertyGroup.RectoPdfiumVersion }
if (-not $WorkDir) { $WorkDir = Join-Path $repoRoot "out\pdfium-build" }
if (-not $OutDir) { $OutDir = Join-Path $repoRoot "out\pdfium-release" }

$rid = "win-$Arch"
$expectedMachine = if ($Arch -eq "arm64") { 0xAA64 } else { 0x8664 }

New-Item -ItemType Directory -Force -Path $WorkDir, $OutDir | Out-Null
$WorkDir = (Resolve-Path $WorkDir).Path
$OutDir = (Resolve-Path $OutDir).Path

# ------------------------------------------------------------------ Locate Visual Studio & Windows SDK
function Find-VisualStudio {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path $vswhere) {
        $json = & $vswhere -all -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -latest -format json | ConvertFrom-Json
        if ($json -and $json.Count -gt 0) {
            return @{ Path = $json[0].installationPath; Major = [int]($json[0].installationVersion -split '\.')[0] }
        }
    }
    foreach ($candidate in @(
        "C:\Program Files\Microsoft Visual Studio\18\Enterprise",
        "C:\Program Files\Microsoft Visual Studio\18\Professional",
        "C:\Program Files\Microsoft Visual Studio\18\Community",
        "C:\Program Files\Microsoft Visual Studio\2022\Enterprise",
        "C:\Program Files\Microsoft Visual Studio\2022\Professional",
        "C:\Program Files\Microsoft Visual Studio\2022\Community",
        "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools",
        "D:\Program\VS"
    )) {
        if (Test-Path (Join-Path $candidate "VC\Auxiliary\Build\vcvarsall.bat")) {
            $isVs2026 = (Test-Path (Join-Path $candidate "VC\Redist\MSVC\v145")) -or
                        (@(Get-ChildItem (Join-Path $candidate "VC\Tools\MSVC\14.5*") -Directory -ErrorAction SilentlyContinue).Count -gt 0)
            return @{ Path = $candidate; Major = $(if ($isVs2026) { 18 } else { 17 }) }
        }
    }
    throw "Visual Studio with C++ build tools (vcvarsall.bat) was not found."
}

$vs = Find-VisualStudio
$vsYear = if ($vs.Major -ge 18) { "2026" } else { "2022" }
$sdkRoot = "${env:ProgramFiles(x86)}\Windows Kits\10"
$sdkVersions = @(Get-ChildItem (Join-Path $sdkRoot "Include") -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
    Sort-Object { [version]$_.Name })
if ($sdkVersions.Count -eq 0) { throw "No Windows 10/11 SDK found under $sdkRoot." }
$sdkVersion = $sdkVersions[-1].Name
$sdkBinX64 = Join-Path $sdkRoot "bin\$sdkVersion\x64"

Write-Host "PDFium build: branch=$Branch version=$Version arch=$Arch vs=$($vs.Path) ($vsYear) sdk=$sdkVersion"

# ------------------------------------------------------------------ Sync depot_tools & PDFium source
$depot = Join-Path $WorkDir "depot_tools"
$pdfium = Join-Path $WorkDir "pdfium"

$env:PATH = "$depot;$sdkBinX64;$env:PATH"
$env:DEPOT_TOOLS_WIN_TOOLCHAIN = "0"
$env:GYP_MSVS_OVERRIDE_PATH = $vs.Path
$env:GYP_MSVS_VERSION = $vsYear
$env:WINDOWSSDKDIR = $sdkRoot
Set-Item -Path "Env:vs${vsYear}_install" -Value $vs.Path

if (-not $SkipSync) {
    if (-not (Test-Path $depot)) {
        git clone --depth 1 https://chromium.googlesource.com/chromium/tools/depot_tools.git $depot
        if ($LASTEXITCODE -ne 0) { throw "git clone depot_tools failed" }
    }

    Push-Location $WorkDir
    try {
        & "$depot\gclient.bat" config --unmanaged https://pdfium.googlesource.com/pdfium.git --custom-var "checkout_configuration=minimal"
        if ($LASTEXITCODE -ne 0) { throw "gclient config failed" }
        Add-Content -Path (Join-Path $WorkDir ".gclient") -Value "target_os = [ 'win' ]"

        if (Test-Path $pdfium) {
            git -C $pdfium reset --hard
            if ($LASTEXITCODE -ne 0) { throw "git reset in $pdfium failed" }
            git -C $pdfium clean -fdx -e out
            if ($LASTEXITCODE -ne 0) { throw "git clean in $pdfium failed" }
            $buildRepo = Join-Path $pdfium "build"
            if (Test-Path (Join-Path $buildRepo ".git")) {
                git -C $buildRepo reset --hard
                if ($LASTEXITCODE -ne 0) { throw "git reset in $buildRepo failed" }
                git -C $buildRepo clean -fdx
                if ($LASTEXITCODE -ne 0) { throw "git clean in $buildRepo failed" }
            }
        }

        $syncRevision = if ($Revision) { $Revision } else { "origin/$Branch" }
        & "$depot\gclient.bat" sync -r $syncRevision --no-history --shallow --nohooks
        if ($LASTEXITCODE -ne 0) { throw "gclient sync failed" }
        & "$depot\gclient.bat" runhooks
        if ($LASTEXITCODE -ne 0) { throw "gclient runhooks failed" }
    }
    finally {
        Pop-Location
    }
}

# ------------------------------------------------------------------ Patch PDFium for Windows shared DLL + -O3 + SSE4.2
function Replace-Once([string]$Path, [string]$Target, [string]$Replacement, [string]$AlreadyMarker = "") {
    $text = Get-Content -Path $Path -Raw
    if ($AlreadyMarker -and $text.Contains($AlreadyMarker)) { return }
    $nl = if ($text.Contains("`r`n")) { "`r`n" } else { "`n" }
    $normTarget = $Target.Replace("`r`n", "`n").Replace("`n", $nl)
    $normRepl = $Replacement.Replace("`r`n", "`n").Replace("`n", $nl)
    if (-not $text.Contains($normTarget)) {
        throw "Patch target not found in $Path"
    }
    $updated = $text.Replace($normTarget, $normRepl)
    Set-Content -Path $Path -Value $updated -NoNewline
}

# 1. Build pdfium as a shared_library with Windows VERSIONINFO resources.rc
Replace-Once (Join-Path $pdfium "BUILD.gn") `
    'component("pdfium") {' `
    'shared_library("pdfium") {' `
    'shared_library("pdfium") {'

# 1b. Optimize pdfium.dll at link time. With ThinLTO, loop and SLP vectorization, unrolling and most of codegen run
#     in the link step, and Chromium's default thinlto_optimize_default config links at /opt:lldlto=0: no IR passes,
#     -O0 codegen. Only targets that swap in thinlto_optimize_max (chrome.dll) are optimized there.
Replace-Once (Join-Path $pdfium "BUILD.gn") `
    'shared_library("pdfium") {' `
    "shared_library(`"pdfium`") {`n  configs -= [ `"//build/config/compiler:thinlto_optimize_default`" ]`n  configs += [ `"//build/config/compiler:thinlto_optimize_max`" ]" `
    'thinlto_optimize_max'

Replace-Once (Join-Path $pdfium "BUILD.gn") `
    "      `"gdi32.lib`",`n      `"user32.lib`",`n    ]" `
    "      `"gdi32.lib`",`n      `"user32.lib`",`n    ]`n    sources = [ `"resources.rc`" ]" `
    'sources = [ "resources.rc" ]'

# 2. Export FPDF_* symbols from shared DLL even when is_component_build = false
$fpdfViewPath = Join-Path $pdfium "public\fpdfview.h"
$fpdfView = Get-Content -Path $fpdfViewPath -Raw
if ($fpdfView -match '(?s)#if defined\(COMPONENT_BUILD\)\r?\n// FPDF_EXPORT.*?#if defined\(WIN32\)(.*?)#endif\s*// defined\(WIN32\)\r?\n#else\r?\n#define FPDF_EXPORT\r?\n#endif\s*// defined\(COMPONENT_BUILD\)') {
    $inner = $Matches[1]
    $fpdfView = $fpdfView.Replace($Matches[0], "#if defined(WIN32)$inner#endif  // defined(WIN32)")
    Set-Content -Path $fpdfViewPath -Value $fpdfView -NoNewline
}

# 3. Direct rc.exe invocation (avoids rc-wrapper quoting issues on Windows)
Replace-Once (Join-Path $pdfium "build\toolchain\win\toolchain.gni") `
    'command = "\"$python_path\" $_tool_wrapper_path rc-wrapper $env rc.exe /nologo $werror$sys_include_flags{{defines}} {{include_dirs}} /fo{{output}} {{source}}"' `
    'command = "rc.exe /nologo $werror$sys_include_flags{{defines}} {{include_dirs}} /fo{{output}} /dENV=$env {{source}}"' `
    'command = "rc.exe /nologo'

# 3b. Skip copying MSVC redist DLLs in static-CRT builds (pdfium.dll only imports inbox OS DLLs,
#     and ARM64 redistributable DLLs are often omitted even when ARM64 static libs are installed).
Replace-Once (Join-Path $pdfium "build\toolchain\win\BUILD.gn") `
    'if (current_toolchain == default_toolchain) {' `
    'if (current_toolchain == default_toolchain && is_component_build) {' `
    'current_toolchain == default_toolchain && is_component_build'

# 4. Upgrade Windows optimize config from -O2 to -O3 (+ SSE4.2 / x86-64-v2 on x64)
Replace-Once (Join-Path $pdfium "build\config\compiler\BUILD.gn") `
    "    cflags = [`n               `"/O2`",`n               `"/clang:-O2`",`n             ] + common_optimize_on_cflags" `
    "    cflags = [`n               `"/O2`",`n               `"/clang:-O3`",`n             ] + common_optimize_on_cflags`n    if (current_cpu == `"x64`") {`n      cflags += [ `"/clang:-march=x86-64-v2`" ]`n    }" `
    '/clang:-march=x86-64-v2'

# 4b. Run the link-time optimization (1b) at -O3 too; thinlto_optimize_max uses /opt:lldlto=2.
Replace-Once (Join-Path $pdfium "build\config\compiler\BUILD.gn") `
    "        lto_opt_level = 2`n" `
    "        lto_opt_level = 3`n" `
    'lto_opt_level = 3'

# 5. Adapt Chromium's hardcoded Windows SDK version & NTDDI macro to the installed SDK.
#    Whether to adapt (and so build without clang modules) is decided from the committed files, not from whether this
#    run patched them: an -SkipSync run (an ARM64 build in a checkout an x64 build already used, say) finds them
#    already patched, and must still turn clang modules off against the same mismatched SDK.
$buildRepo = Join-Path $pdfium "build"
function Get-PristineBuildFile([string]$RelativePath) {
    $text = git -C $buildRepo show "HEAD:$RelativePath" 2>$null
    if ($LASTEXITCODE -ne 0 -or -not $text) { throw "Could not read the committed $RelativePath from $buildRepo." }
    return ($text -join "`n")
}

$useClangModules = "true"
$setupToolchain = Join-Path $buildRepo "toolchain\win\setup_toolchain.py"
if ((Get-PristineBuildFile "toolchain/win/setup_toolchain.py") -match "SDK_VERSION\s*=\s*'([^']+)'") {
    $expectedSdk = $Matches[1]
    if (-not (Test-Path (Join-Path $sdkRoot "Include\$expectedSdk\um"))) {
        Write-Host "Adapting setup_toolchain.py SDK_VERSION $expectedSdk -> $sdkVersion"
        $stText = Get-Content -Path $setupToolchain -Raw
        $stText = [regex]::Replace($stText, "SDK_VERSION\s*=\s*'[^']+'", "SDK_VERSION = '$sdkVersion'")
        Set-Content -Path $setupToolchain -Value $stText -NoNewline
        $useClangModules = "false"
    }
}

$sdkddkver = Get-Content -Path (Join-Path $sdkRoot "Include\$sdkVersion\shared\sdkddkver.h") -Raw
$winBuildGn = Join-Path $buildRepo "config\win\BUILD.gn"
if ((Get-PristineBuildFile "config/win/BUILD.gn") -match 'NTDDI_VERSION=(NTDDI_[A-Z0-9_]+)') {
    $macro = $Matches[1]
    if (-not $sdkddkver.Contains("#define $macro")) {
        Write-Host "Adapting $macro -> NTDDI_WIN11_GE for SDK $sdkVersion"
        $wbText = Get-Content -Path $winBuildGn -Raw
        $wbText = $wbText.Replace("NTDDI_VERSION=$macro", "NTDDI_VERSION=NTDDI_WIN11_GE")
        Set-Content -Path $winBuildGn -Value $wbText -NoNewline
        $useClangModules = "false"
    }
}

# 6. Write resources.rc, chrome/VERSION (for is_official_build timestamp), and dummy PGO stamp files
$verParts = @($Version.Split('.'))
while ($verParts.Count -lt 4) { $verParts += "0" }
$verCsv = ($verParts[0..3] -join ',')
$rcTemplate = Get-Content -Path (Join-Path $PSScriptRoot "resources.rc.in") -Raw
$rcContent = $rcTemplate.Replace("@VERSION_CSV@", $verCsv).Replace("@VERSION@", $Version).Replace("@YEAR@", (Get-Date -Format "yyyy"))
Set-Content -Path (Join-Path $pdfium "resources.rc") -Value $rcContent -Encoding ASCII

New-Item -ItemType Directory -Force -Path (Join-Path $pdfium "chrome\build") | Out-Null
Set-Content -Path (Join-Path $pdfium "chrome\VERSION") -Value "MAJOR=$($verParts[0])`nMINOR=$($verParts[1])`nBUILD=$($verParts[2])`nPATCH=$($verParts[3])`n" -Encoding ASCII
Set-Content -Path (Join-Path $pdfium "chrome\build\win64.pgo.txt") -Value "pdfium.profdata`n" -Encoding ASCII
Set-Content -Path (Join-Path $pdfium "chrome\build\win-arm64.pgo.txt") -Value "pdfium.profdata`n" -Encoding ASCII

function Invoke-PdfiumCompile([string]$OutName, [int]$PgoPhase, [string]$ProfPath = "") {
    $dir = Join-Path $pdfium "out\$OutName"
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $thinLto = if ($PgoPhase -eq 1) { "false" } else { "true" }
    $lines = @(
        "is_debug = false",
        "is_official_build = true",
        "chrome_pgo_phase = $PgoPhase",
        "use_thin_lto = $thinLto",
        "use_clang_modules = $useClangModules",
        "symbol_level = 0",
        "pdf_is_standalone = true",
        "pdf_use_partition_alloc = false",
        "target_cpu = `"$Arch`"",
        "target_os = `"win`"",
        "pdf_enable_v8 = false",
        "pdf_enable_xfa = false",
        "treat_warnings_as_errors = false",
        "is_component_build = false"
    )
    if ($PgoPhase -eq 2) {
        $lines += "pgo_data_path = `"$($ProfPath.Replace('\', '/'))`""
    }
    Set-Content -Path (Join-Path $dir "args.gn") -Value ($lines -join "`n") -Encoding ASCII

    Push-Location $pdfium
    try {
        & "$depot\gn.bat" gen "out\$OutName" | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "gn gen out\$OutName failed" }
        & "$depot\ninja.bat" -C "out\$OutName" pdfium | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "ninja out\$OutName failed" }
    }
    finally {
        Pop-Location
    }
    return (Join-Path $dir "pdfium.dll")
}

# Copies PDFium's test PDFs (testing/resources, kept in its folders) to $Destination and expands its .in templates there.
function New-PgoCorpus([string]$Destination) {
    if (Test-Path $Destination) { Remove-Item -Recurse -Force $Destination }
    $resources = Join-Path $pdfium "testing\resources"
    $fixup = Join-Path $pdfium "testing\tools\fixup_pdf_template.py"
    $files = @(Get-ChildItem $resources -Recurse -File | Where-Object { $_.Extension -in ".pdf", ".in" })
    foreach ($folder in ($files | Group-Object DirectoryName)) {
        $target = Join-Path $Destination ([IO.Path]::GetRelativePath($resources, $folder.Name))
        New-Item -ItemType Directory -Force -Path $target | Out-Null
        $folder.Group | Where-Object Extension -eq ".pdf" | Copy-Item -Destination $target
        $templates = @($folder.Group | Where-Object Extension -eq ".in" | ForEach-Object FullName)
        # In batches: python3.bat goes through cmd.exe, whose command line stops at 8,191 characters.
        for ($i = 0; $i -lt $templates.Count; $i += 25) {
            $batch = $templates[$i..([Math]::Min($i + 24, $templates.Count - 1))]
            & "$depot\python3.bat" $fixup --output-dir $target @batch | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "fixup_pdf_template.py failed in $($folder.Name)" }
        }
    }
    $count = @(Get-ChildItem $Destination -Recurse -File -Filter *.pdf).Count
    Write-Host "PGO corpus: $count PDFs from PDFium's testing/resources in $Destination"
}

# ------------------------------------------------------------------ PGO Phase 1 -> Train -> Merge -> Phase 2
# The profile is recorded on the architecture it's for. x64 is trained here; ARM64 is cross-compiled instrumented here
# (-InstrumentOnly), trained on a Windows on Arm machine with tools/pdfium/train.ps1, and then built with -PgoDataPath.
if (-not $PgoDataPath -or $InstrumentOnly) {
    if ($Arch -ne "x64" -and -not $InstrumentOnly) {
        throw "An ARM64 profile has to be recorded on ARM64: build with -InstrumentOnly, run tools/pdfium/train.ps1 on ARM64, then build with -PgoDataPath."
    }

    # Ensure matching llvm-profdata.exe is available without clobbering the main clang install.
    $llvmBin = Join-Path $pdfium "third_party\llvm-build\Release+Asserts\bin"
    $llvmProf = Join-Path $WorkDir "llvm-profdata.exe"
    if (-not (Test-Path $llvmProf)) {
        $bundledProf = Join-Path $llvmBin "llvm-profdata.exe"
        if (Test-Path $bundledProf) {
            Copy-Item $bundledProf $llvmProf -Force
        }
        else {
            $py = Join-Path $pdfium "third_party\cpython3\host\bin\python3.exe"
            & $py (Join-Path $pdfium "tools\clang\scripts\update.py") --package=coverage_tools
            if ($LASTEXITCODE -ne 0) { throw "Failed to download llvm-profdata (coverage_tools)" }
            Copy-Item (Join-Path $llvmBin "llvm-profdata.exe") $llvmProf -Force
            & $py (Join-Path $pdfium "tools\clang\scripts\update.py")
            if ($LASTEXITCODE -ne 0) { throw "Failed to restore clang toolchain" }
        }
    }

    Write-Host "=== PGO Phase 1: Building instrumented $rid pdfium.dll ==="
    $phase1Dll = Invoke-PdfiumCompile -OutName "pgo1_$Arch" -PgoPhase 1

    # PDFium's own test files cover what Recto's workload doesn't (embedded and CID fonts, xref streams, JBIG2, JPX,
    # shadings, transparency, forms...). The hand-written ones are templates that fixup_pdf_template.py expands.
    $corpusDir = Join-Path $WorkDir "pgo_corpus"
    New-PgoCorpus -Destination $corpusDir

    if ($InstrumentOnly) {
        # What tools/pdfium/train.ps1 needs on the other machine.
        $kit = Join-Path $OutDir "pgo-train-$rid"
        if (Test-Path $kit) { Remove-Item -Recurse -Force $kit }
        New-Item -ItemType Directory -Force -Path $kit | Out-Null
        Copy-Item $phase1Dll (Join-Path $kit "pdfium.dll")
        Copy-Item $llvmProf $kit
        Copy-Item $corpusDir (Join-Path $kit "corpus") -Recurse
        Write-Host "Staged the instrumented $rid pdfium.dll, llvm-profdata.exe and the corpus in $kit"
        return
    }

    Write-Host "=== PGO Training: Running Recto.Tools pgo-train workload ==="
    $PgoDataPath = Join-Path $OutDir "pdfium-$Arch.profdata"
    & (Join-Path $PSScriptRoot "train.ps1") -Dll $phase1Dll -Corpus $corpusDir -LlvmProfdata $llvmProf -Output $PgoDataPath
}
else {
    $PgoDataPath = (Resolve-Path $PgoDataPath).Path
}

Write-Host "=== PGO Phase 2: Building final optimized $rid pdfium.dll ==="
$finalDll = Invoke-PdfiumCompile -OutName "pgo2_$Arch" -PgoPhase 2 -ProfPath $PgoDataPath

# ------------------------------------------------------------------ Verify PE header & stage release zip
$bytes = [IO.File]::ReadAllBytes($finalDll)
$pe = [BitConverter]::ToInt32($bytes, 0x3C)
$machine = [BitConverter]::ToUInt16($bytes, $pe + 4)
if ($machine -ne $expectedMachine) {
    throw ("Built pdfium.dll has PE machine 0x{0:X4}, expected 0x{1:X4} ({2})." -f $machine, $expectedMachine, $rid)
}

$sha256 = (Get-FileHash -Path $finalDll -Algorithm SHA256).Hash
Write-Host ("Built {0} pdfium.dll: {1:F2} MB, machine=0x{2:X4}, SHA256={3}" -f $rid, ($bytes.Length / 1MB), $machine, $sha256)

$stageDir = Join-Path $WorkDir "stage_$rid"
if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
New-Item -ItemType Directory -Force -Path (Join-Path $stageDir "licenses") | Out-Null

Copy-Item $finalDll (Join-Path $stageDir "pdfium.dll")
Set-Content -Path (Join-Path $stageDir "VERSION") -Value "Branch: $Branch`nVersion: $Version`nArch: $rid`nSHA256: $sha256`n" -Encoding ASCII

# Harvest PDFium and bundled third-party license texts
$licenseMap = @{
    "pdfium.txt"                 = "LICENSE"
    "abseil.txt"                 = "third_party\abseil-cpp\LICENSE"
    "agg23.txt"                  = "third_party\agg23\copying"
    "dragonbox-Apache2-LLVM.txt" = "third_party\dragonbox\src\LICENSE-Apache2-LLVM"
    "dragonbox-Boost.txt"        = "third_party\dragonbox\src\LICENSE-Boost"
    "fast_float.txt"             = "third_party\fast_float\src\LICENSE-MIT"
    "freetype.txt"               = "third_party\freetype\src\LICENSE.TXT"
    "harfbuzz.txt"               = "third_party\harfbuzz\src\COPYING"
    "highway.txt"                = "third_party\highway\src\LICENSE"
    "icu.txt"                    = "third_party\icu\LICENSE"
    "lcms.txt"                   = "third_party\lcms\src\LICENSE"
    "libjpeg_turbo.ijg"          = "third_party\libjpeg_turbo\README.ijg"
    "libjpeg_turbo.md"           = "third_party\libjpeg_turbo\LICENSE.md"
    "libopenjpeg.txt"            = "third_party\libopenjpeg\src\LICENSE"
    "libpng.txt"                 = "third_party\libpng\LICENSE"
    "llvm-libc.txt"              = "third_party\llvm-libc\src\LICENSE.TXT"
    "simdutf.txt"                = "third_party\simdutf\LICENSE"
    "zlib.txt"                   = "third_party\zlib\LICENSE"
}
# A missing source means upstream moved or dropped a license file. Fail instead of shipping without it: the bump PR
# replaces licenses/PDFium with exactly what is staged here, and build.yml checks against that same folder.
$missingLicenses = @($licenseMap.GetEnumerator() | Where-Object { -not (Test-Path (Join-Path $pdfium $_.Value)) } |
    ForEach-Object { "$($_.Key) <- $($_.Value)" })
if ($missingLicenses.Count -gt 0) {
    throw "License files not found in the PDFium checkout; update `$licenseMap in tools/pdfium/build.ps1:`n  $($missingLicenses -join "`n  ")"
}
foreach ($kv in $licenseMap.GetEnumerator()) {
    Copy-Item (Join-Path $pdfium $kv.Value) (Join-Path $stageDir "licenses\$($kv.Key)")
}

$zipPath = Join-Path $OutDir "pdfium-$rid.zip"
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $zipPath -CompressionLevel Optimal

Set-Content -Path (Join-Path $OutDir "pdfium-$rid.sha256") -Value "$sha256  pdfium.dll ($rid)" -Encoding ASCII
Write-Host "Staged $zipPath"
