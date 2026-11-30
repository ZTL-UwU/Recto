<#
.SYNOPSIS
  Downloads and verifies Recto's pinned custom pdfium.dll from GitHub Releases into the local cache.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$BaseUrl,
    [Parameter(Mandatory)] [ValidateSet("win-x64", "win-arm64")] [string]$Rid,
    [Parameter(Mandatory)] [string]$Destination,
    [string]$ExpectedSha256 = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if (-not $ExpectedSha256) {
    throw "No SHA-256 is pinned for the $Rid pdfium.dll (RectoPdfiumSha256$(if ($Rid -eq 'win-arm64') { 'WinArm64' } else { 'WinX64' }) in build/Pdfium.props). Pin the hash from the 'Build PDFium' release, or pass -p:RectoPdfiumDll=<path> to use a local pdfium.dll."
}

$expectedMachine = if ($Rid -eq "win-arm64") { 0xAA64 } else { 0x8664 }

# Get-FileHash lives in Microsoft.PowerShell.Utility, which Windows PowerShell can fail to load when it inherits
# PowerShell 7's PSModulePath (as on the GitHub Actions runners), so hash with .NET directly.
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

function Test-PdfiumDll([string]$Path) {
    if (-not (Test-Path $Path)) { return $false }
    $bytes = [IO.File]::ReadAllBytes($Path)
    if ($bytes.Length -lt 0x40) { return $false }
    $pe = [BitConverter]::ToInt32($bytes, 0x3C)
    if ($pe -lt 0 -or $pe + 6 -gt $bytes.Length) { return $false }
    $machine = [BitConverter]::ToUInt16($bytes, $pe + 4)
    if ($machine -ne $expectedMachine) {
        throw ("{0} is for machine 0x{1:X4}, expected 0x{2:X4} ({3})." -f $Path, $machine, $expectedMachine, $Rid)
    }
    $actual = Get-Sha256 $Path
    return $actual -eq $ExpectedSha256.Trim().ToUpperInvariant()
}

# Fast path without acquiring the mutex when the cached DLL already matches.
if (Test-PdfiumDll $Destination) { exit 0 }

$destDir = Split-Path -Parent $Destination
New-Item -ItemType Directory -Force -Path $destDir | Out-Null

# Serialize parallel MSBuild projects targeting the same cache path.
$sha = [Security.Cryptography.SHA256]::Create()
try {
    $hashBytes = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($Destination.ToLowerInvariant()))
    $mutexName = "Local\RectoPdfiumFetch_" + ([BitConverter]::ToString($hashBytes) -replace '-', '')
}
finally {
    $sha.Dispose()
}
$mutex = [Threading.Mutex]::new($false, $mutexName)
$acquired = $false
try {
    $acquired = $mutex.WaitOne([TimeSpan]::FromMinutes(5))
    if (-not $acquired) { throw "Timed out waiting for another build to finish downloading pdfium.dll." }

    if (Test-PdfiumDll $Destination) { exit 0 }

    $asset = "pdfium-$Rid.zip"
    $url = "$($BaseUrl.TrimEnd('/'))/$asset"
    $tmpDir = Join-Path $destDir ("tmp-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null
    try {
        $zipPath = Join-Path $tmpDir $asset
        Write-Host "Downloading $url..."
        $headers = @{ "User-Agent" = "Recto-Build" }
        if ($env:GITHUB_TOKEN) { $headers["Authorization"] = "Bearer $env:GITHUB_TOKEN" }
        try {
            Invoke-WebRequest -Uri $url -OutFile $zipPath -Headers $headers -UseBasicParsing
        }
        catch {
            throw "Failed to download $url ($($_.Exception.Message)). Run the 'Build PDFium' GitHub Action to publish the release, or pass -p:RectoPdfiumDll=<path> to use a local pdfium.dll."
        }

        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $extractedDll = Join-Path $tmpDir "pdfium.dll"
        $zip = [IO.Compression.ZipFile]::OpenRead($zipPath)
        try {
            $entry = $zip.Entries | Where-Object { $_.Name -eq "pdfium.dll" } | Select-Object -First 1
            if (-not $entry) { throw "$asset did not contain pdfium.dll." }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $extractedDll, $true)
        }
        finally {
            $zip.Dispose()
        }

        if (-not (Test-PdfiumDll $extractedDll)) {
            $actual = Get-Sha256 $extractedDll
            throw "SHA-256 mismatch for $Rid pdfium.dll: expected '$ExpectedSha256', got '$actual'."
        }

        Move-Item -Path $extractedDll -Destination $Destination -Force
    }
    finally {
        Remove-Item -Recurse -Force $tmpDir -ErrorAction SilentlyContinue
    }
}
finally {
    if ($acquired) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
