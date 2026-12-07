# DORMANT until the template package is released. 1.0.0-preview.1 ships four packages and no template
# (McpTasks.Templates is IsPackable=false, REF-001 deferred). Nothing in the release path runs this script:
# release.yml does not call it. It stays in the repository, and its helper self-tests run under the
# "dormant: template package" section of Test-ReleaseScripts.ps1. Re-enable with the template package
# (see the comment at $script:DeferredPackageIds in ReleaseCommon.ps1).
#
# Template smoke test (CLD-036): installs the template package into an ISOLATED template hive (never the
# user's own), generates a project from every template of the package, builds it, and removes everything.
#
#   powershell -File eng/release/Test-TemplatePackage.ps1 -PackageFolder <folder with the packed nupkg files>
#   powershell -File eng/release/Test-TemplatePackage.ps1 -FromNuGet -Version 1.0.0-preview.1    # after publishing
#
# Local folder mode: the build restores McpTasks.* ONLY from a local feed made of the packed packages and every
# other package from nuget.org (package source mapping), with an empty NuGet cache of its own, so nothing
# stale or unpublished can be picked up by accident. Everything lives in one temp directory that is deleted
# at the end, also on failure. Exit 0 when it worked.

[CmdletBinding()]
param(
    [string]$PackageFolder = '',
    [switch]$FromNuGet,
    [string]$Version = '',
    [switch]$KeepTemp
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/ReleaseCommon.ps1"
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

# Reads the templates (identity, shortName, name) of a template package without installing it.
function Get-PackageTemplates([string]$NupkgPath) {
    $zip = [IO.Compression.ZipFile]::OpenRead($NupkgPath)
    try {
        $found = @()
        foreach ($e in @($zip.Entries | Where-Object { $_.FullName -match '(^|/)\.template\.config/template\.json$' })) {
            $reader = New-Object IO.StreamReader($e.Open())
            try { $json = $reader.ReadToEnd() } finally { $reader.Dispose() }
            $doc = $json | ConvertFrom-Json
            $short = @($doc.shortName)[0]
            $found += [pscustomobject]@{ Identity = [string]$doc.identity; ShortName = [string]$short; Name = [string]$doc.name; Entry = $e.FullName }
        }
        return $found
    }
    finally { $zip.Dispose() }
}

# Pure. NuGet.config: McpTasks.* from the local feed only, everything else from nuget.org.
function New-LocalFeedConfig([string]$FeedPath) {
    return @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local-feed" value="$FeedPath" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local-feed">
      <package pattern="McpTasks.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
"@
}

function Invoke-Dotnet([string[]]$Arguments) {
    Write-Host "  dotnet $($Arguments -join ' ')"
    & dotnet @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) failed with exit code $LASTEXITCODE" }
}

if ($MyInvocation.InvocationName -ne '.') {
    if (-not $FromNuGet -and (-not $PackageFolder -or -not (Test-Path $PackageFolder))) { throw "PackageFolder not found: '$PackageFolder'" }
    if ($FromNuGet -and -not $Version) { throw '-FromNuGet needs -Version.' }
    $temp = Join-Path ([IO.Path]::GetTempPath()) ("mcptasks-template-" + [guid]::NewGuid().ToString('N'))
    $hive = Join-Path $temp 'hive'
    $feed = Join-Path $temp 'feed'
    $out = Join-Path $temp 'out'
    $oldPackages = $env:NUGET_PACKAGES
    $oldTelemetry = $env:DOTNET_CLI_TELEMETRY_OPTOUT
    $failed = $null
    try {
        New-Item -ItemType Directory -Force -Path $hive, $feed, $out | Out-Null
        $env:NUGET_PACKAGES = Join-Path $temp 'packages'          # never the user's package cache
        $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
        $templates = @()
        if ($FromNuGet) {
            Invoke-Dotnet @('new', 'install', "McpTasks.Templates::$Version", '--debug:custom-hive', $hive)
            Invoke-Dotnet @('new', 'list', '--debug:custom-hive', $hive)
            Write-Host '  (templates of a published package are listed above; generation uses the names found in the package after download)'
            $cached = Get-ChildItem -Path $hive -Recurse -Filter 'McpTasks.Templates*.nupkg' -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($cached) { $templates = @(Get-PackageTemplates $cached.FullName) }
        }
        else {
            Get-ChildItem -Path $PackageFolder -File | Where-Object { $_.Name -like '*.nupkg' -and $_.Name -notlike '*.snupkg' } | Copy-Item -Destination $feed
            $tpl = @(Get-ChildItem -Path $feed -File -Filter 'McpTasks.Templates.*.nupkg')
            if ($tpl.Count -ne 1) { throw "Expected exactly one McpTasks.Templates nupkg in $PackageFolder, found $($tpl.Count)." }
            $templates = @(Get-PackageTemplates $tpl[0].FullName)
            if ($templates.Count -eq 0) { throw 'The template package holds no template (no .template.config/template.json): nothing to generate. The template content is not written yet.' }
            [IO.File]::WriteAllText((Join-Path $out 'NuGet.config'), (New-LocalFeedConfig $feed))
            Invoke-Dotnet @('new', 'install', $tpl[0].FullName, '--debug:custom-hive', $hive)
        }
        if ($templates.Count -eq 0) { throw 'The template package holds no template.' }
        foreach ($t in $templates) {
            Write-Host "== template $($t.ShortName) ($($t.Identity))"
            $proj = Join-Path $out ('app-' + $t.ShortName)
            Invoke-Dotnet @('new', $t.ShortName, '-o', $proj, '--debug:custom-hive', $hive)
            Invoke-Dotnet @('build', $proj, '-c', 'Release', '--nologo', '-nodeReuse:false', '-p:UseSharedCompilation=false')
        }
        Write-Host "OK: $($templates.Count) template(s) generated and built."
    }
    catch { $failed = $_.Exception.Message; Write-Host "::error::$failed" }
    finally {
        $env:NUGET_PACKAGES = $oldPackages
        $env:DOTNET_CLI_TELEMETRY_OPTOUT = $oldTelemetry
        if ($KeepTemp) { Write-Host "Kept: $temp" }
        else { Remove-Item -Recurse -Force -Path $temp -ErrorAction SilentlyContinue }
    }
    if ($failed) { exit 1 }
    exit 0
}
