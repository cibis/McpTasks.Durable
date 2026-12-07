# Looks at nuget.org through the public flat container (CLD-031, CLD-033). Read-only: it never pushes.
#
#   -Mode Absent   exit 1 when any of the packages already has the version (the validate job).
#   -Mode Present  poll until every package lists the version, at most -TimeoutMinutes (verify-published).
#   -DryRun        print the URLs that would be read and do nothing else (no network).
#
#   powershell -File eng/release/Wait-NuGetIndex.ps1 -Version 1.0.0-preview.1 -Mode Absent
#   powershell -File eng/release/Wait-NuGetIndex.ps1 -Version 1.0.0-preview.1 -Mode Present -TimeoutMinutes 15
#   powershell -File eng/release/Wait-NuGetIndex.ps1 -Version 1.0.0-preview.1 -Mode Present -DryRun

[CmdletBinding()]
param(
    [string]$Version = '',
    [ValidateSet('Absent', 'Present')][string]$Mode = 'Absent',
    [string[]]$PackageIds = @(),
    [int]$TimeoutMinutes = 15,
    [int]$PollSeconds = 20,
    [string]$BaseUrl = 'https://api.nuget.org/v3-flatcontainer',
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/ReleaseCommon.ps1"

# Pure. The flat container index of a package id (ids are lower case in the URL).
function Get-FlatContainerUrl([string]$Id, [string]$BaseUrl = 'https://api.nuget.org/v3-flatcontainer') {
    return ('{0}/{1}/index.json' -f $BaseUrl.TrimEnd('/'), $Id.ToLowerInvariant())
}

# Pure. True when the index JSON ({"versions":[...]}) lists the version (NuGet compares versions without case).
function Test-VersionInIndex([string]$IndexJson, [string]$Version) {
    if ([string]::IsNullOrWhiteSpace($IndexJson)) { return $false }
    $doc = $IndexJson | ConvertFrom-Json
    if (-not $doc.PSObject.Properties['versions']) { return $false }
    foreach ($v in @($doc.versions)) {
        if ([string]::Equals([string]$v, $Version, [StringComparison]::OrdinalIgnoreCase)) { return $true }
    }
    return $false
}

# One read of the index. Returns the JSON text, or '' when the package does not exist at all (HTTP 404).
function Read-FlatContainerIndex([string]$Url) {
    try {
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    } catch { }
    try {
        $r = Invoke-WebRequest -Uri $Url -UseBasicParsing -TimeoutSec 30
        return [string]$r.Content
    }
    catch {
        $resp = $_.Exception.Response
        if ($null -ne $resp -and [int]$resp.StatusCode -eq 404) { return '' }
        throw
    }
}

if ($MyInvocation.InvocationName -ne '.') {
    if (-not $Version) { throw 'Give -Version.' }
    if (@($PackageIds).Count -eq 0) { $PackageIds = $script:PackageIds }
    if ($DryRun) {
        foreach ($id in $PackageIds) { Write-Host ("[dry-run] would read {0} and look for {1} ({2})" -f (Get-FlatContainerUrl $id $BaseUrl), $Version, $Mode) }
        exit 0
    }
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    while ($true) {
        $listed = @(); $missing = @()
        foreach ($id in $PackageIds) {
            $json = Read-FlatContainerIndex (Get-FlatContainerUrl $id $BaseUrl)
            if (Test-VersionInIndex $json $Version) { $listed += $id } else { $missing += $id }
        }
        if ($Mode -eq 'Absent') {
            if ($listed.Count -gt 0) {
                Write-Host "::error::Version $Version already exists on nuget.org for: $($listed -join ', '). A version can never be pushed twice."
                exit 1
            }
            Write-Host "Version $Version is free for all $($PackageIds.Count) packages."
            exit 0
        }
        if ($missing.Count -eq 0) { Write-Host "All $($PackageIds.Count) packages list version $Version."; exit 0 }
        if ((Get-Date) -ge $deadline) {
            Write-Host "::error::Not listed on nuget.org after $TimeoutMinutes minutes: $($missing -join ', ')."
            exit 1
        }
        Write-Host "Waiting for: $($missing -join ', ')"
        Start-Sleep -Seconds $PollSeconds
    }
}
