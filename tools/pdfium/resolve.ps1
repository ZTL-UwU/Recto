<#
.SYNOPSIS
  Works out what a Build PDFium run does: which PDFium branch it builds, and whether it builds, publishes and opens a PR.

.DESCRIPTION
  Without -Branch, picks the PDFium branch of the latest Chromium Stable release for Windows. Without -Version, labels
  the release <milestone>.0.<branch number> from Chromium Dash (the pinned version if -Branch is the pinned branch). It
  looks up the branch's upstream commit and reports:

  - should_build: false on a scheduled run when the branch isn't on pdfium.googlesource.com yet, when the repo already
    pins a newer branch, or when release pdfium-<version> already exists.
  - publish: whether to publish the GitHub Release (always on a scheduled run).
  - open_pr: whether to open the PR that bumps the pin (only when publishing).

  A published release is never replaced implicitly: builds pin its DLLs' SHA-256s, and PGO + LTO rebuilds aren't
  bit-for-bit reproducible. So a manual run that would publish over an existing release fails unless -Overwrite is set.

  In the workflow the results go to $GITHUB_OUTPUT. Run it locally to see what a run would do, for instance what the
  daily run would pick: pwsh tools/pdfium/resolve.ps1 -Scheduled (checking for releases needs gh to be signed in).
#>
[CmdletBinding()]
param(
    # Upstream PDFium branch, such as chromium/8179. Blank for the latest Chromium Stable.
    [string]$Branch = "",
    # Label for release pdfium-<version>. Blank to derive it.
    [string]$Version = "",
    # A scheduled run: skips instead of failing, and always publishes and opens the PR.
    [switch]$Scheduled,
    [switch]$Publish,
    [switch]$PullRequest,
    [switch]$Overwrite,
    # owner/name, for the release check. Defaults to the workflow's repository, or the one gh sees here.
    [string]$Repository = $env:GITHUB_REPOSITORY
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "../..")).Path
$props = [IO.File]::ReadAllText((Join-Path $repoRoot "build/Pdfium.props"))
$currentBranch = [regex]::Match($props, '<RectoPdfiumBranch>([^<]*)</RectoPdfiumBranch>').Groups[1].Value
$currentVersion = [regex]::Match($props, '<RectoPdfiumVersion>([^<]*)</RectoPdfiumVersion>').Groups[1].Value

$willPublish = $Scheduled -or $Publish
$willOpenPr = $willPublish -and ($Scheduled -or $PullRequest)
$commit = ""

function Write-Result([bool]$Build) {
    $result = [ordered]@{
        should_build  = $Build
        branch        = $Branch
        version       = $Version
        pdfium_commit = $commit
        publish       = $willPublish
        open_pr       = $willOpenPr
    }
    foreach ($key in $result.Keys) {
        $value = $result[$key]
        $line = "$key=$(if ($value -is [bool]) { "$value".ToLowerInvariant() } else { $value })"
        Write-Host $line
        if ($env:GITHUB_OUTPUT) { Add-Content -Path $env:GITHUB_OUTPUT -Value $line }
    }
}

function Skip([string]$Reason) {
    Write-Host "$Reason; skipping."
    Write-Result $false
    exit 0
}

# Chromium Dash leaves out fields it has no value for, which strict mode would trip on.
function Get-Field($Object, [string]$Name) {
    $property = $Object.PSObject.Properties[$Name]
    if ($property) { $property.Value } else { $null }
}

if (-not $Branch) {
    # Invoke-RestMethod returns a JSON array as one object; piping it enumerates it.
    $releases = Invoke-RestMethod "https://chromiumdash.appspot.com/fetch_releases?channel=Stable&platform=Windows&num=1"
    $release = $releases | Select-Object -First 1
    $chromeVersion = Get-Field $release "version"
    if (-not $chromeVersion) { throw "Chromium Dash returned no Stable release for Windows." }
    $milestone, $null, $branchNumber, $null = $chromeVersion.Split('.')
    $Branch = "chromium/$branchNumber"
    if (-not $Version) { $Version = "$milestone.0.$branchNumber" }
    Write-Host "Latest Chromium Stable for Windows: $chromeVersion -> $Branch ($Version)"
}
elseif (-not $Version) {
    if ($Branch -eq $currentBranch -and $currentVersion) {
        $Version = $currentVersion
    }
    elseif ($Branch -match '^chromium/(\d+)$') {
        $branchNumber = $Matches[1]
        $milestones = Invoke-RestMethod "https://chromiumdash.appspot.com/fetch_milestones?only_branched=true&num=12"
        $milestone = $milestones | Where-Object {
            $pdfiumBranch = Get-Field $_ "pdfium_branch"
            if (-not $pdfiumBranch) { $pdfiumBranch = Get-Field $_ "chromium_branch" }
            "$pdfiumBranch" -eq $branchNumber
        } | Select-Object -First 1 | ForEach-Object { Get-Field $_ "milestone" }
        $Version = if ($milestone) { "$milestone.0.$branchNumber" } else { "0.0.$branchNumber" }
    }
    else {
        throw "Pass -Version for a branch other than chromium/<number> ($Branch)."
    }
}

$heads = git ls-remote --heads https://pdfium.googlesource.com/pdfium "refs/heads/$Branch"
if ($LASTEXITCODE -ne 0) { throw "git ls-remote failed for $Branch." }
if ($heads) { $commit = (@($heads)[0] -split '\s+')[0] }
if (-not $commit) {
    if ($Scheduled) { Skip "Upstream PDFium branch $Branch isn't published yet" }
    throw "Upstream PDFium branch $Branch isn't on pdfium.googlesource.com."
}

if ($Scheduled -and $Branch -match '^chromium/(\d+)$') {
    $target = [int]$Matches[1]
    if ($currentBranch -match '^chromium/(\d+)$' -and $target -lt [int]$Matches[1]) {
        Skip "The repo already pins $currentBranch, newer than $Branch"
    }
}

if ($willPublish) {
    if (-not $Repository) { $Repository = gh repo view --json nameWithOwner --jq .nameWithOwner }
    $tag = "pdfium-$Version"
    $response = gh api "repos/$Repository/releases/tags/$tag" --silent 2>&1
    if ($LASTEXITCODE -eq 0) {
        if ($Scheduled) { Skip "Release $tag is already published" }
        if (-not $Overwrite) {
            throw "Release $tag already exists. Set overwrite_release (-Overwrite) to replace its assets, or choose another version."
        }
    }
    elseif ("$response" -notmatch 'HTTP 404') {
        throw "Couldn't check for release ${tag}: $response"
    }
}

Write-Result $true
# The release check leaves $LASTEXITCODE at 1 when the release doesn't exist yet (the HTTP 404 above), and the
# workflow's pwsh step exits with $LASTEXITCODE when its script ends, so end with an explicit success.
exit 0
