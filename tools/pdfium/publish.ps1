<#
.SYNOPSIS
  Publishes a Build PDFium run: checksums, the pdfium-<version> GitHub Release and the PR that bumps Recto's pin.

.DESCRIPTION
  Reads pdfium-win-x64.zip and pdfium-win-arm64.zip, with the .sha256 of each DLL, from -ReleaseDir (build.ps1's
  -OutDir) and writes SHA256SUMS.txt next to them. Then:

  - With -Release, creates the GitHub Release pdfium-<version>. An existing release fails unless -Overwrite is set, in
    which case its assets are replaced.
  - Updates the pin in the working tree: build/Pdfium.props, the PDFium branch and version THIRD-PARTY-NOTICES.md names,
    and licenses/PDFium/ from -Licenses. Without -PullRequest that's left there, so git diff shows what the bump changes.
  - With -PullRequest, commits that to chore/pdfium-<version>, force-pushes it and opens or updates the PR.
    -DispatchBuild then starts the Build workflow on that branch, since pushes and PRs made with the workflow's own
    token don't trigger it.

  gh uses GH_TOKEN when it's set, as in the workflow, and otherwise its own sign-in.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$Branch,
    [Parameter(Mandatory)] [string]$Version,
    # Upstream PDFium commit the DLLs were built from.
    [Parameter(Mandatory)] [string]$Commit,
    [Parameter(Mandatory)] [string]$ReleaseDir,
    # The license texts build.ps1 staged, such as <WorkDir>\stage_win-x64\licenses.
    [Parameter(Mandatory)] [string]$Licenses,
    [switch]$Release,
    [switch]$Overwrite,
    [switch]$PullRequest,
    [switch]$DispatchBuild,
    # owner/name. Defaults to the workflow's repository, or the one gh sees here.
    [string]$Repository = $env:GITHUB_REPOSITORY
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $true

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "../..")).Path
$ReleaseDir = (Resolve-Path $ReleaseDir).Path
$Licenses = (Resolve-Path $Licenses).Path
if (-not $Repository) { $Repository = gh repo view --json nameWithOwner --jq .nameWithOwner }
$tag = "pdfium-$Version"

function Write-Summary([string]$Text) {
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content -Path $env:GITHUB_STEP_SUMMARY -Value $Text }
    else { Write-Host $Text }
}

function Test-Release {
    $PSNativeCommandUseErrorActionPreference = $false
    $response = gh api "repos/$Repository/releases/tags/$tag" --silent 2>&1
    if ($LASTEXITCODE -eq 0) { return $true }
    if ("$response" -match 'HTTP 404') { return $false }
    throw "Couldn't check for release ${tag}: $response"
}

# ------------------------------------------------------------------ Checksums
$zips = @{}
$dllSha = @{}
foreach ($rid in "win-x64", "win-arm64") {
    $zips[$rid] = Join-Path $ReleaseDir "pdfium-$rid.zip"
    $dllSha[$rid] = (Get-Content (Join-Path $ReleaseDir "pdfium-$rid.sha256") -Raw).Split(' ')[0].Trim()
}
$sumsPath = Join-Path $ReleaseDir "SHA256SUMS.txt"
@(
    "$($dllSha['win-x64'])  pdfium-win-x64/pdfium.dll"
    "$($dllSha['win-arm64'])  pdfium-win-arm64/pdfium.dll"
    "$((Get-FileHash $zips['win-x64'] -Algorithm SHA256).Hash)  pdfium-win-x64.zip"
    "$((Get-FileHash $zips['win-arm64'] -Algorithm SHA256).Hash)  pdfium-win-arm64.zip"
) | Set-Content -Path $sumsPath -Encoding ASCII

Write-Summary @"
### Custom PDFium $Version (``$Branch``)

Upstream commit: ``$Commit``

``````xml
<RectoPdfiumBranch>$Branch</RectoPdfiumBranch>
<RectoPdfiumVersion>$Version</RectoPdfiumVersion>
<RectoPdfiumSha256WinX64>$($dllSha['win-x64'])</RectoPdfiumSha256WinX64>
<RectoPdfiumSha256WinArm64>$($dllSha['win-arm64'])</RectoPdfiumSha256WinArm64>
``````
"@

# ------------------------------------------------------------------ GitHub Release
if ($Release) {
    $notesPath = Join-Path $ReleaseDir "release-notes.md"
    @"
Custom PGO + ThinLTO + ``-O3`` PDFium build for Recto from upstream ``$Branch`` (``$Commit``):
- **win-x64**: Official + ThinLTO (optimized at link time) + ``-O3`` + ``-march=x86-64-v2`` (SSE4.2) + 2-phase PGO
- **win-arm64**: Official + ThinLTO (optimized at link time) + ``-O3`` + 2-phase PGO, its profile recorded on Windows on Arm
- V8 and XFA disabled. The PGO profiles come from Recto's PDFium workload plus PDFium's own test files; the win-x64 DLL passed ``Recto.Tests``, and the win-arm64 one ran the training workload.

``````
$(Get-Content $sumsPath -Raw)
``````
"@ | Set-Content -Path $notesPath -Encoding UTF8

    $assets = $zips['win-x64'], $zips['win-arm64'], $sumsPath
    if (Test-Release) {
        if (-not $Overwrite) { throw "Release $tag already exists; pass -Overwrite to replace its assets." }
        gh release upload $tag @assets --repo $Repository --clobber
        gh release edit $tag --repo $Repository --notes-file $notesPath --latest=false
    }
    else {
        gh release create $tag @assets --repo $Repository --title "PDFium $Version ($Branch)" --notes-file $notesPath --latest=false
    }
    Write-Summary "Release: https://github.com/$Repository/releases/tag/$tag"
}

# ------------------------------------------------------------------ Pin
# Everything is checked before anything is written, so a failure doesn't leave the pin half updated.
$utf8 = New-Object Text.UTF8Encoding($false)
$propsPath = Join-Path $repoRoot "build/Pdfium.props"
$props = [IO.File]::ReadAllText($propsPath)
$oldBranch = [regex]::Match($props, '<RectoPdfiumBranch>([^<]*)</RectoPdfiumBranch>').Groups[1].Value
$oldVersion = [regex]::Match($props, '<RectoPdfiumVersion>([^<]*)</RectoPdfiumVersion>').Groups[1].Value
$pins = [ordered]@{
    RectoPdfiumBranch         = $Branch
    RectoPdfiumVersion        = $Version
    RectoPdfiumSha256WinX64   = $dllSha['win-x64']
    RectoPdfiumSha256WinArm64 = $dllSha['win-arm64']
}
foreach ($name in $pins.Keys) {
    $props = [regex]::Replace($props, "<$name>[^<]*</$name>", "<$name>$($pins[$name])</$name>")
}

# The shipped notices name the PDFium branch and version; keep them in step with the pin.
$noticesPath = Join-Path $repoRoot "THIRD-PARTY-NOTICES.md"
$notices = [IO.File]::ReadAllText($noticesPath)
foreach ($change in @(@($oldBranch, $Branch), @($oldVersion, $Version))) {
    $old, $new = $change
    if ($old -eq $new) { continue }
    if (-not $notices.Contains("``$old``")) { throw "THIRD-PARTY-NOTICES.md doesn't mention ``$old``; update it by hand." }
    $notices = $notices.Replace("``$old``", "``$new``")
}

[IO.File]::WriteAllText($propsPath, $props, $utf8)
[IO.File]::WriteAllText($noticesPath, $notices, $utf8)
$licensesDir = Join-Path $repoRoot "licenses/PDFium"
Get-ChildItem $licensesDir -File -ErrorAction SilentlyContinue | Remove-Item -Force
Copy-Item (Join-Path $Licenses "*") $licensesDir -Force

if (-not $PullRequest) { return }

# ------------------------------------------------------------------ Pull request
Push-Location $repoRoot
try {
    $paths = "build/Pdfium.props", "THIRD-PARTY-NOTICES.md", "licenses/PDFium"
    if (-not (git status --porcelain -- @paths)) {
        Write-Host "build/Pdfium.props, THIRD-PARTY-NOTICES.md and licenses/PDFium/ are already up to date."
        return
    }

    $prBranch = "chore/pdfium-$Version"
    $title = "chore: bump PDFium to $Version ($Branch)"
    if ($env:GITHUB_ACTIONS) {
        git config user.name "github-actions[bot]"
        git config user.email "41898282+github-actions[bot]@users.noreply.github.com"
    }
    git checkout -B $prBranch
    git add -- @paths
    git commit -m $title
    git push --force origin "HEAD:refs/heads/$prBranch"

    $bodyPath = Join-Path $ReleaseDir "pr-body.md"
    @"
Updates Recto's pinned custom PDFium build to **$Version** (``$Branch``, upstream commit ``$Commit``).

- Release: https://github.com/$Repository/releases/tag/$tag
- **win-x64** (PGO + ThinLTO + ``-O3`` + SSE4.2): ``$($dllSha['win-x64'])``
- **win-arm64** (PGO + ThinLTO + ``-O3``): ``$($dllSha['win-arm64'])``
- The win-x64 DLL passed ``Recto.Tests`` and the win-arm64 one ran the PGO training workload in the Build PDFium workflow. The **Build** workflow publishes both architectures from this branch, checks the DLLs' PE machine and the license files, and runs the tests.
"@ | Set-Content -Path $bodyPath -Encoding UTF8

    $existingPr = gh pr list --repo $Repository --head $prBranch --state open --json number --jq '.[0].number'
    if ($existingPr) {
        # gh pr edit fails on this repo with a Projects (classic) GraphQL deprecation error; the REST API doesn't.
        $prUrl = gh api -X PATCH "repos/$Repository/pulls/$existingPr" -f "title=$title" -F "body=@$bodyPath" --jq '.html_url'
    }
    else {
        $baseBranch = gh repo view $Repository --json defaultBranchRef --jq .defaultBranchRef.name
        $prUrl = gh pr create --repo $Repository --base $baseBranch --head $prBranch --title $title --body-file $bodyPath
    }
    Write-Host "PR ready: $prUrl"
    Write-Summary "Pull request: $prUrl"

    if ($DispatchBuild) {
        gh workflow run build.yml --repo $Repository --ref $prBranch
        Write-Summary "Dispatched the Build workflow on ``$prBranch``."
    }
}
finally {
    Pop-Location
}
