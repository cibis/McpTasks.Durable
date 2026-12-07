# Checks the packed packages before anything is published (CLD-035). Reads the .nupkg and .snupkg files of one
# folder; touches nothing else, no network.
#
#   powershell -File eng/release/Test-Packages.ps1 -Folder <packages folder> [-Version 1.0.0-preview.1] [-AllowMissingRepository]
#
# -Local is for the local rehearsal only: it accepts the version 0.0.0-local.N (the release minimum refuses it)
# and a folder without git, which has no repository url or commit. The release workflow never uses it.
# Exit 0 when the folder is acceptable, 1 with the list of problems otherwise.

[CmdletBinding()]
param(
    [string]$Folder = '',
    [string]$Version = '',
    [switch]$Local
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/ReleaseCommon.ps1"
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

# Database drivers the core package must not depend on (architecture decision: drivers belong to the providers).
$script:DriverPattern = '^(Npgsql|Microsoft\.Data\.SqlClient|System\.Data\.SqlClient|Microsoft\.Data\.Sqlite|MySql|MySqlConnector|Oracle\.|Testcontainers)'

# Reads the entry names and the nuspec text of a package file.
function Read-PackageFile([string]$Path) {
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $names = @($zip.Entries | ForEach-Object { $_.FullName })
        $spec = $zip.Entries | Where-Object { $_.FullName -like '*.nuspec' -and $_.FullName -notlike '*/*' } | Select-Object -First 1
        $text = ''
        if ($null -ne $spec) {
            $reader = New-Object IO.StreamReader($spec.Open())
            try { $text = $reader.ReadToEnd() } finally { $reader.Dispose() }
        }
        return [pscustomobject]@{ Path = $Path; Entries = $names; Nuspec = $text }
    }
    finally { $zip.Dispose() }
}

# Pure over parsed packages. Returns { Problems; Notes; Packages }.
function Test-PackageSet($Packages, $Symbols, [string]$ExpectedVersion, [bool]$Local) {
    $AllowMissingRepository = $Local
    $problems = New-Object System.Collections.Generic.List[string]
    $notes = New-Object System.Collections.Generic.List[string]
    $info = @{}
    $versions = @{}

    foreach ($p in $Packages) {
        if (-not $p.Nuspec) { $problems.Add("$([IO.Path]::GetFileName($p.Path)): no nuspec"); continue }
        $xml = New-Object Xml.XmlDocument
        try { $xml.LoadXml($p.Nuspec) } catch { $problems.Add("$([IO.Path]::GetFileName($p.Path)): nuspec is not XML"); continue }
        $meta = $xml.SelectSingleNode("//*[local-name()='metadata']")
        function Get-Field([string]$n) { $e = $meta.SelectSingleNode("*[local-name()='$n']"); if ($e) { return $e.InnerText.Trim() } return '' }
        $id = Get-Field 'id'; $ver = Get-Field 'version'
        $info[$id] = [pscustomobject]@{ Id = $id; Version = $ver; Xml = $xml; Meta = $meta; Entries = $p.Entries; Path = $p.Path }
        $versions[$ver] = $true
        if ([IO.Path]::GetFileName($p.Path) -cne "$id.$ver.nupkg") { $problems.Add("$([IO.Path]::GetFileName($p.Path)): file name does not match id.version of the nuspec ($id.$ver)") }
    }

    # exactly the release packages of ReleaseCommon.ps1 (four in 1.0.0-preview.1)
    foreach ($id in $script:PackageIds) { if (-not $info.ContainsKey($id)) { $problems.Add("missing package $id") } }
    foreach ($id in @($info.Keys)) {
        if ($script:PackageIds -cnotcontains $id) {
            if ($script:DeferredPackageIds -ccontains $id) { $problems.Add("unexpected package ${id}: it is deferred to a later preview and must not be packed or released yet") }
            else { $problems.Add("unexpected package ${id}: it is not in the release package list of eng/release/ReleaseCommon.ps1 (the release is $($script:PackageIds -join ', '))") }
        }
    }
    if (@($Packages).Count -ne $script:PackageIds.Count) { $problems.Add("expected exactly $($script:PackageIds.Count) .nupkg files, found $(@($Packages).Count)") }

    # one version everywhere
    if ($versions.Count -gt 1) { $problems.Add("packages carry different versions: $(@($versions.Keys) -join ', ')") }
    $version = @($versions.Keys) | Select-Object -First 1
    if ($ExpectedVersion -and $version -and $version -cne $ExpectedVersion) { $problems.Add("package version $version is not the expected $ExpectedVersion") }
    if ($version) {
        if ($Local -and $version -cmatch '^0\.0\.0-local\.\d+$') { $notes.Add("version $version is a local rehearsal version (never accepted by the release pipeline)") }
        else { try { $null = Assert-ReleaseVersion $version } catch { $problems.Add("package version: $($_.Exception.Message)") } }
    }

    # symbol packages: one snupkg for each library, none for others
    $symNames = @($Symbols | ForEach-Object { [IO.Path]::GetFileName($_.Path) })
    foreach ($id in $script:SymbolPackageIds) {
        if ($version -and ($symNames -cnotcontains "$id.$version.snupkg")) { $problems.Add("missing symbols package $id.$version.snupkg") }
    }
    foreach ($n in $symNames) {
        $ok = $false
        foreach ($id in $script:SymbolPackageIds) { if ($version -and $n -ceq "$id.$version.snupkg") { $ok = $true } }
        if (-not $ok) { $problems.Add("unexpected symbols package $n") }
    }

    foreach ($id in @($info.Keys)) {
        $i = $info[$id]
        $m = $i.Meta
        $field = { param($n) $e = $m.SelectSingleNode("*[local-name()='$n']"); if ($e) { $e.InnerText.Trim() } else { '' } }
        # metadata
        $lic = $m.SelectSingleNode("*[local-name()='license']")
        if (-not $lic -or $lic.GetAttribute('type') -ne 'expression' -or -not $lic.InnerText.Trim()) { $problems.Add("${id}: no license expression") }
        $readme = & $field 'readme'
        if (-not $readme) { $problems.Add("${id}: no readme in the nuspec") }
        elseif (@($i.Entries | Where-Object { $_ -ceq $readme }).Count -eq 0) { $problems.Add("${id}: readme '$readme' is not in the package") }
        $repo = $m.SelectSingleNode("*[local-name()='repository']")
        if (-not $repo -or -not $repo.GetAttribute('type')) { $problems.Add("${id}: no repository type") }
        if (-not $repo -or -not $repo.GetAttribute('url')) {
            if ($AllowMissingRepository) { $notes.Add("${id}: no repository url (allowed for the local rehearsal)") } else { $problems.Add("${id}: no repository url") }
        }
        elseif ($repo.GetAttribute('url') -notmatch '^https://') { $problems.Add("${id}: repository url is not https: $($repo.GetAttribute('url'))") }
        if (-not $repo -or -not $repo.GetAttribute('commit')) {
            if ($AllowMissingRepository) { $notes.Add("${id}: no repository commit (allowed for the local rehearsal)") } else { $problems.Add("${id}: no repository commit") }
        }
        if (-not (& $field 'authors')) { $problems.Add("${id}: no authors") }
        if (-not (& $field 'tags')) { $problems.Add("${id}: no tags") }
        $desc = & $field 'description'
        if (-not $desc) { $problems.Add("${id}: no description") }
        elseif ($desc -ceq 'Package Description' -or $desc -ceq $id) { $problems.Add("${id}: description is the SDK default ('$desc')") }
        if (-not (& $field 'projectUrl')) { $notes.Add("${id}: no projectUrl (src/Directory.Build.props TODO; not a failure)") }

        # content that must not ship
        foreach ($e in $i.Entries) {
            if ($e -match '(?i)(^|/)CLAUDE\.md$') { $problems.Add("${id}: contains $e") }
            if ($e -match '(?i)(^|/)Contracts/README\.md$') { $problems.Add("${id}: contains $e") }
        }

        # absolute build paths and user names in the nuspec
        if ($i.Xml.OuterXml -match '(?i)\b[A-Z]:\\|\\Users\\|/home/[a-z]|/Users/[a-z]|/runner/|/mnt/[a-z]/') { $problems.Add("${id}: the nuspec holds an absolute path") }
        $user = $env:USERNAME
        if (-not $user) { $user = $env:USER }
        if ($user -and $user.Length -ge 3 -and $i.Xml.OuterXml.IndexOf($user, [StringComparison]::OrdinalIgnoreCase) -ge 0) { $problems.Add("${id}: the nuspec holds the build user name") }

        # dependencies
        $deps = @($i.Xml.SelectNodes("//*[local-name()='dependency']") | ForEach-Object { [pscustomobject]@{ Id = $_.GetAttribute('id'); Range = $_.GetAttribute('version') } })
        if ($id -ceq 'McpTasks.Durable') {
            foreach ($d in $deps) { if ($d.Id -match $script:DriverPattern) { $problems.Add("${id}: depends on the database driver $($d.Id)") } }
        }
        if ($id -ceq 'McpTasks.Durable.PostgreSql' -or $id -ceq 'McpTasks.Durable.SqlServer') {
            $core = @($deps | Where-Object { $_.Id -ceq 'McpTasks.Durable' })
            if ($core.Count -eq 0) { $problems.Add("${id}: no dependency on McpTasks.Durable") }
            else {
                $ranges = @($core | ForEach-Object { $_.Range } | Select-Object -Unique)
                $exact = "[$($i.Version)]"
                $notes.Add("${id}: depends on McpTasks.Durable $($ranges -join ', ') ($(if ($ranges -ceq $exact) { 'exact' } else { 'OPEN range' }))")
                if (@($ranges | Where-Object { $_ -cne $exact }).Count -gt 0) { $problems.Add("${id}: the dependency on McpTasks.Durable is '$($ranges -join ', ')', expected the exact range $exact") }
            }
        }
    }
    return [pscustomobject]@{ Problems = @($problems); Notes = @($notes); Packages = $info }
}

if ($MyInvocation.InvocationName -ne '.') {
    if (-not $Folder -or -not (Test-Path $Folder)) { throw "Folder not found: '$Folder'" }
    $pkgs = @(Get-ChildItem -Path $Folder -File | Where-Object { $_.Name -like '*.nupkg' -and $_.Name -notlike '*.snupkg' } | ForEach-Object { Read-PackageFile $_.FullName })
    $syms = @(Get-ChildItem -Path $Folder -File | Where-Object { $_.Name -like '*.snupkg' } | ForEach-Object { [pscustomobject]@{ Path = $_.FullName } })
    $other = @(Get-ChildItem -Path $Folder -File | Where-Object { $_.Name -notlike '*.nupkg' -and $_.Name -notlike '*.snupkg' -and $_.Name -ne 'SHA256SUMS.txt' })
    $r = Test-PackageSet -Packages $pkgs -Symbols $syms -ExpectedVersion $Version -Local ([bool]$Local)
    foreach ($o in $other) { $r.Problems += "unexpected file in the folder: $($o.Name)" }
    Write-Host "Packages in $Folder"
    foreach ($id in $script:PackageIds) {
        if ($r.Packages.ContainsKey($id)) {
            $f = Get-Item $r.Packages[$id].Path
            Write-Host ("  {0} {1}  {2:N0} bytes, {3} entries" -f $id, $r.Packages[$id].Version, $f.Length, @($r.Packages[$id].Entries).Count)
        }
    }
    Write-Host "  symbols: $(@($syms | ForEach-Object { [IO.Path]::GetFileName($_.Path) }) -join ', ')"
    foreach ($n in $r.Notes) { Write-Host "  note: $n" }
    if ($r.Problems.Count -gt 0) {
        foreach ($p in $r.Problems) { Write-Host "::error::$p" }
        Write-Host "FAILED: $($r.Problems.Count) problem(s)."
        exit 1
    }
    Write-Host 'OK: the package set is acceptable.'
    exit 0
}
