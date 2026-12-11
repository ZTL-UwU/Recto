<#
.SYNOPSIS
  Checks that a built Recto has everything it ships with.

.DESCRIPTION
  Checks a published folder (the unpackaged build, as zipped or put in the installer) or a Store .msix for the
  files Recto needs at run time and the license texts it ships with. For a folder, -Arch also checks that the
  native binaries are built for that architecture: a pdfium.dll for the wrong one only fails at the first call
  into it. CI runs this on every build it makes, and so does tools/installer/build.ps1.

.EXAMPLE
  pwsh tools/check-build.ps1 out/win-x64 -Arch x64
  pwsh tools/check-build.ps1 out/installer-stage/win-arm64 -Arch arm64 -Thumbnails
  pwsh tools/check-build.ps1 out/msix/Recto_1.1.0.0_x64.msix
#>
[CmdletBinding()]
param(
    # A published folder, or an .msix.
    [Parameter(Mandatory, Position = 0)]
    [string]$Path,
    # The architecture the binaries must be for; checked for a folder only.
    [ValidateSet("", "x64", "arm64")]
    [string]$Arch = "",
    # The File Explorer thumbnail handler must be there too, as in the installer. A package always has it.
    [switch]$Thumbnails
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
# .NET resolves relative paths against the process's directory, not PowerShell's location.
$Path = (Resolve-Path $Path).Path
$msix = $Path.EndsWith(".msix", [StringComparison]::OrdinalIgnoreCase)
$name = Split-Path $Path -Leaf

$required = @(
    "pdfium.dll",
    "licenses/LICENSE.txt",
    "licenses/THIRD-PARTY-NOTICES.md",
    "licenses/dotnet-LICENSE.txt",
    "licenses/dotnet-THIRD-PARTY-NOTICES.txt"
)
$required += Get-ChildItem (Join-Path $repoRoot "licenses/PDFium") -File | ForEach-Object { "licenses/PDFium/$($_.Name)" }
if ($msix) {
    # The manifest registers the thumbnail handler at the package root. The Store installs the Windows App SDK as a
    # framework package, so its license texts come with that, and the XAML is compiled into the package's resources.pri.
    $required += "Recto.Thumbnails.dll"
}
else {
    # Recto.pri holds the compiled XAML; the app crashes on launch without it.
    $required += "Recto.exe", "Recto.pri", "licenses/WindowsAppSDK-license.txt", "licenses/WindowsAppSDK-NOTICE.txt"
    if ($Thumbnails) { $required += "Recto.Thumbnails.dll" }
}

if ($msix) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $entries = $zip.Entries.FullName
        foreach ($file in $required) { if ($entries -notcontains $file) { throw "$name is missing $file" } }
    }
    finally { $zip.Dispose() }
}
else {
    foreach ($file in $required) { if (-not (Test-Path (Join-Path $Path $file))) { throw "$name is missing $file" } }
}

if ($Arch -and -not $msix) {
    # The IMAGE_FILE_HEADER machine field.
    $expected = if ($Arch -eq "arm64") { 0xAA64 } else { 0x8664 }
    foreach ($binary in $required | Where-Object { $_ -like "*.exe" -or $_ -like "*.dll" }) {
        $bytes = [IO.File]::ReadAllBytes((Join-Path $Path $binary))
        if ($bytes.Length -lt 0x40) { throw "$binary is too small to be a PE binary." }
        $pe = [BitConverter]::ToInt32($bytes, 0x3C)
        if ($pe -lt 0 -or $pe + 6 -gt $bytes.Length) { throw "$binary has an invalid PE header." }
        $machine = [BitConverter]::ToUInt16($bytes, $pe + 4)
        if ($machine -ne $expected) { throw ("{0} is for machine 0x{1:X4}, expected 0x{2:X4} ({3})" -f $binary, $machine, $expected, $Arch) }
    }
}

Write-Host "$name has everything it ships with$(if ($Arch -and -not $msix) { " and is built for $Arch" })."
