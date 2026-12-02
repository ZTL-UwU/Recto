<#
.SYNOPSIS
  Builds Recto's Windows installer (Inno Setup 7) for x64 or ARM64.

.DESCRIPTION
  Publishes Recto (unpackaged, Native AOT) and its File Explorer thumbnail handler
  (src/Recto.Thumbnails) unless -SourceDir / -ThumbnailsDll are supplied, verifies the
  native binaries and license files, fetches pinned Inno Setup 7.1.1 in portable mode
  into out/tools/inno-7.1.1 (verified by SHA-256), and compiles tools/installer/Recto.iss
  into out/release/Recto-<version>-win-<arch>-setup.exe.

.EXAMPLE
  pwsh tools/installer/build.ps1
  pwsh tools/installer/build.ps1 -Arch arm64
  pwsh tools/installer/build.ps1 -Arch x64 -Version 1.1.0 -SourceDir out/portable/win-x64 -OutDir out/release
#>
[CmdletBinding()]
param(
    [ValidateSet("x64", "arm64")]
    [string]$Arch = $(if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq "Arm64") { "arm64" } else { "x64" }),
    # Display version for the installer and filename (defaults to <Version> in src/Recto/Recto.csproj).
    [string]$Version = "",
    # Existing published unpackaged Recto directory. When omitted, this script runs dotnet publish.
    [string]$SourceDir = "",
    # Existing published Recto.Thumbnails.dll. When omitted, taken from SourceDir if present or published here.
    [string]$ThumbnailsDll = "",
    # Where the compiled setup .exe is written.
    [string]$OutDir = "",
    # Optional path to an Inno Setup 7+ ISCC.exe. When omitted, downloads the pinned portable copy into out/tools.
    [string]$IsccPath = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $true

$InnoVersion = "7.1.1"
$InnoTag = "is-7_1_1"
$InnoAsset = "innosetup-$InnoVersion-x64.exe"
$InnoUrl = "https://github.com/jrsoftware/issrc/releases/download/$InnoTag/$InnoAsset"
$InnoSha256 = "8A5A6711C3766A6E5FB74F280BA0E3551E719CE94538D901FDBD1F8F9920B3F0"

# ValidateSet ignores case, but the runtime ID, file name and Recto.iss expect lowercase.
$Arch = $Arch.ToLowerInvariant()
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "../..")).Path
$rid = "win-$Arch"
$platform = if ($Arch -eq "arm64") { "ARM64" } else { "x64" }
$expectedMachine = if ($Arch -eq "arm64") { 0xAA64 } else { 0x8664 }

if (-not $Version) {
    $csproj = [xml](Get-Content (Join-Path $repoRoot "src/Recto/Recto.csproj"))
    $versionNode = $csproj.SelectSingleNode("/Project/PropertyGroup/Version")
    if (-not $versionNode) { throw "Could not find <Version> in src/Recto/Recto.csproj." }
    $Version = $versionNode.InnerText.Trim()
}
if ($Version -notmatch '^(\d+\.\d+\.\d+)(?:-[0-9A-Za-z.-]+)?$') {
    throw "Version '$Version' must be SemVer (e.g. 1.1.0 or 1.1.0-rc.1)."
}
$fileVersion = "$($Matches[1]).0"

if (-not $OutDir) { $OutDir = Join-Path $repoRoot "out/release" }
elseif (-not [IO.Path]::IsPathRooted($OutDir)) { $OutDir = Join-Path $repoRoot $OutDir }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$OutDir = (Resolve-Path $OutDir).Path

function Get-Sha256([string]$Path) {
    $sha = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($Path)
    try {
        return ([BitConverter]::ToString($sha.ComputeHash($stream)) -replace '-', '')
    }
    finally {
        $stream.Dispose()
        $sha.Dispose()
    }
}

function Assert-PeMachine([string]$Path, [uint16]$Expected) {
    $bytes = [IO.File]::ReadAllBytes($Path)
    if ($bytes.Length -lt 0x40) { throw "$Path is too small to be a PE binary." }
    $pe = [BitConverter]::ToInt32($bytes, 0x3C)
    if ($pe -lt 0 -or $pe + 6 -gt $bytes.Length) { throw "$Path has an invalid PE header." }
    $machine = [BitConverter]::ToUInt16($bytes, $pe + 4)
    if ($machine -ne $Expected) {
        throw ("{0} is for machine 0x{1:X4}, expected 0x{2:X4} ({3})." -f $Path, $machine, $Expected, $rid)
    }
}

function Ensure-InnoSetup {
    if ($IsccPath) {
        if (-not (Test-Path $IsccPath)) { throw "ISCC.exe not found at '$IsccPath'." }
        return (Resolve-Path $IsccPath).Path
    }

    $innoDir = Join-Path $repoRoot "out/tools/inno-$InnoVersion"
    $iscc = Join-Path $innoDir "ISCC.exe"
    if (Test-Path $iscc) { return $iscc }

    $tmpDir = Join-Path $repoRoot ("out/tools/tmp-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null
    try {
        $installer = Join-Path $tmpDir $InnoAsset
        Write-Host "Downloading Inno Setup $InnoVersion..."
        $headers = @{ "User-Agent" = "Recto-Build" }
        Invoke-WebRequest -Uri $InnoUrl -OutFile $installer -Headers $headers -UseBasicParsing

        $actualSha = Get-Sha256 $installer
        if ($actualSha -ne $InnoSha256) {
            throw "SHA-256 mismatch for ${InnoAsset}: expected '$InnoSha256', got '$actualSha'."
        }

        New-Item -ItemType Directory -Force -Path $innoDir | Out-Null
        Write-Host "Extracting portable Inno Setup $InnoVersion into $innoDir..."
        $proc = Start-Process -FilePath $installer -ArgumentList @(
            "/PORTABLE=1",
            "/CURRENTUSER",
            "/VERYSILENT",
            "/SUPPRESSMSGBOXES",
            "/NORESTART",
            "/NOICONS",
            "/DIR=`"$innoDir`""
        ) -Wait -PassThru
        if ($proc.ExitCode -ne 0) {
            throw "Inno Setup installation failed with exit code $($proc.ExitCode)."
        }
        if (-not (Test-Path $iscc)) {
            throw "ISCC.exe was not found in '$innoDir' after installing Inno Setup."
        }
        return $iscc
    }
    finally {
        Remove-Item -Recurse -Force $tmpDir -ErrorAction SilentlyContinue
    }
}

# Native AOT finds the linker through vcvarsall.bat, which fails unless vswhere.exe is on PATH.
$vsInstaller = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
if (-not (Get-Command vswhere.exe -ErrorAction SilentlyContinue) -and (Test-Path $vsInstaller)) {
    $env:PATH += ";$vsInstaller"
}

$stageDir = Join-Path $repoRoot "out/installer-stage/$rid"
$resolvedSource = if ($SourceDir) { (Resolve-Path $SourceDir).Path } else { "" }
$sameAsStage = $resolvedSource -and ([IO.Path]::GetFullPath($resolvedSource).TrimEnd('\') -ieq [IO.Path]::GetFullPath($stageDir).TrimEnd('\'))

if (-not $sameAsStage) {
    if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
}

if ($resolvedSource) {
    if (-not $sameAsStage) {
        Write-Host "Staging published app from $resolvedSource..."
        Copy-Item -Path (Join-Path $resolvedSource "*") -Destination $stageDir -Recurse -Force
    }
}
else {
    Write-Host "Publishing Recto ($rid, Release, Native AOT)..."
    dotnet publish (Join-Path $repoRoot "src/Recto/Recto.csproj") -c Release -p:Platform=$platform -r $rid -o $stageDir --nologo
}

if ($ThumbnailsDll) {
    Copy-Item -Path (Resolve-Path $ThumbnailsDll).Path -Destination (Join-Path $stageDir "Recto.Thumbnails.dll") -Force
}
elseif (-not (Test-Path (Join-Path $stageDir "Recto.Thumbnails.dll"))) {
    $thumbOut = Join-Path $repoRoot "out/installer-stage/thumbnails-$rid"
    if (Test-Path $thumbOut) { Remove-Item -Recurse -Force $thumbOut }
    Write-Host "Publishing Recto.Thumbnails ($rid, Release, Native AOT)..."
    dotnet publish (Join-Path $repoRoot "src/Recto.Thumbnails/Recto.Thumbnails.csproj") -c Release -r $rid -o $thumbOut --nologo
    Copy-Item -Path (Join-Path $thumbOut "Recto.Thumbnails.dll") -Destination (Join-Path $stageDir "Recto.Thumbnails.dll") -Force
}

# Strip debug symbols from the staged installer payload.
Get-ChildItem -Path $stageDir -Recurse -Filter "*.pdb" -File | Remove-Item -Force

# Verify required files and native binary architectures before packing.
$licenses = @(
    "LICENSE.txt",
    "THIRD-PARTY-NOTICES.md",
    "WindowsAppSDK-license.txt",
    "WindowsAppSDK-NOTICE.txt",
    "dotnet-LICENSE.txt",
    "dotnet-THIRD-PARTY-NOTICES.txt"
)
$licenses += Get-ChildItem (Join-Path $repoRoot "licenses/PDFium") -File | ForEach-Object { "PDFium/$($_.Name)" }
foreach ($file in @("Recto.exe", "Recto.pri", "pdfium.dll", "Recto.Thumbnails.dll") + ($licenses | ForEach-Object { "licenses/$_" })) {
    if (-not (Test-Path (Join-Path $stageDir $file))) {
        throw "Installer stage is missing $file"
    }
}
Assert-PeMachine (Join-Path $stageDir "Recto.exe") $expectedMachine
Assert-PeMachine (Join-Path $stageDir "pdfium.dll") $expectedMachine
Assert-PeMachine (Join-Path $stageDir "Recto.Thumbnails.dll") $expectedMachine

$iscc = Ensure-InnoSetup
$issPath = Join-Path $PSScriptRoot "Recto.iss"
$baseName = "Recto-$Version-$rid-setup"

Write-Host "Compiling installer $baseName.exe..."
& $iscc `
    "/DAppVersion=$Version" `
    "/DAppFileVersion=$fileVersion" `
    "/DAppArch=$Arch" `
    "/DSourceDir=$stageDir" `
    "/DOutputDir=$OutDir" `
    "/DOutputBaseFilename=$baseName" `
    $issPath

$setupExe = Join-Path $OutDir "$baseName.exe"
if (-not (Test-Path $setupExe)) { throw "Expected installer at $setupExe was not produced." }
$sizeMb = [Math]::Round((Get-Item $setupExe).Length / 1MB, 2)
Write-Host "Built $setupExe ($sizeMb MB)"
