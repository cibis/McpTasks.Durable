# Release version of a tag or of the workflow input (CLD-030): strict SemVer, not below the minimum release
# version (ReleaseCommon.ps1), a CHANGELOG section for it. Prints the result; with -GitHubOutput appends
# version, tag, prerelease to $GITHUB_OUTPUT; with -NotesFile writes that version's CHANGELOG section.
#
#   powershell -File eng/release/Get-ReleaseVersion.ps1 -Tag v1.0.0-preview.1 [-ChangelogPath CHANGELOG.md] [-NotesFile notes.md] [-GitHubOutput]
#   powershell -File eng/release/Get-ReleaseVersion.ps1 -Version 1.0.0-preview.1
#
# Nothing here touches the network.

[CmdletBinding()]
param(
    [string]$Tag = '',
    [string]$Version = '',
    [string]$ChangelogPath = '',
    [string]$NotesFile = '',
    [switch]$GitHubOutput
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/ReleaseCommon.ps1"

# Pure. Body of the section "## [<version>]" of a Keep a Changelog text, or $null when there is none.
function Get-ChangelogSection([string]$Text, [string]$Version) {
    $lines = $Text -split "`r?`n"
    $start = -1
    $head = '^##\s*\[' + [regex]::Escape($Version) + '\]'
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match $head) { $start = $i; break }
    }
    if ($start -lt 0) { return $null }
    $body = New-Object System.Collections.Generic.List[string]
    for ($i = $start + 1; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match '^##\s') { break }
        if ($lines[$i] -match '^\[[^\]]+\]:\s') { break }   # link reference definitions at the end
        $body.Add($lines[$i])
    }
    $result = ($body -join "`n").Trim()
    if ($result.Length -eq 0) { return $null }
    return $result
}

# Pure. Exactly one of -Tag (v<semver>, optionally refs/tags/...) and -Version (<semver>, one optional leading v).
function Resolve-ReleaseVersion([string]$Tag, [string]$Version) {
    if (($Tag -and $Version) -or (-not $Tag -and -not $Version)) { throw 'Give exactly one of -Tag and -Version.' }
    if ($Tag) {
        $t = $Tag -replace '^refs/tags/', ''
        if ($t -cnotmatch '^v') { throw "Tag '$t' must start with a lower case 'v' followed by the version." }
        $text = $t.Substring(1)
    }
    else {
        $text = $Version
        if ($text -cmatch '^v') { $text = $text.Substring(1) }
    }
    $v = Assert-ReleaseVersion $text
    return [pscustomobject]@{
        Version      = $text
        Tag          = "v$text"
        IsPrerelease = (@($v.PreRelease).Count -gt 0)
    }
}

if ($MyInvocation.InvocationName -ne '.') {
    $r = Resolve-ReleaseVersion -Tag $Tag -Version $Version
    if (-not $ChangelogPath) { $ChangelogPath = Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) 'CHANGELOG.md' }
    if (-not (Test-Path $ChangelogPath)) { throw "CHANGELOG not found: $ChangelogPath" }
    $notes = Get-ChangelogSection -Text ([IO.File]::ReadAllText($ChangelogPath)) -Version $r.Version
    if ($null -eq $notes) { throw "CHANGELOG.md has no non-empty section '## [$($r.Version)]'. Add it before releasing." }
    if ($NotesFile) { [IO.File]::WriteAllText($NotesFile, $notes + "`n") }
    Write-Host "Release version $($r.Version) (tag $($r.Tag)), prerelease: $($r.IsPrerelease), minimum $($script:MinimumReleaseVersion)."
    if ($GitHubOutput -and $env:GITHUB_OUTPUT) {
        Add-Content -Path $env:GITHUB_OUTPUT -Value @("version=$($r.Version)", "tag=$($r.Tag)", "prerelease=$($r.IsPrerelease.ToString().ToLowerInvariant())") -Encoding utf8
    }
    exit 0
}
