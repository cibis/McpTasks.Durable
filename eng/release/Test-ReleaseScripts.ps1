# Self-tests of the release scripts and of release.yml (CLD-029 to CLD-036). No network, no nuget.org, no
# Docker, no Pester: plain assertions.
#
#   powershell -File eng/release/Test-ReleaseScripts.ps1
#
# Exit 0 when every check passes. Works in Windows PowerShell 5.1 and PowerShell 7.

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$script:pass = 0
$script:fail = 0

function Assert-True([bool]$Condition, [string]$Name) {
    if ($Condition) { $script:pass++; Write-Host "  ok   $Name" }
    else { $script:fail++; Write-Host "  FAIL $Name" }
}
function Assert-Throws([scriptblock]$Block, [string]$Pattern, [string]$Name) {
    $msg = $null
    try { & $Block | Out-Null } catch { $msg = $_.Exception.Message }
    Assert-True ($null -ne $msg -and $msg -match $Pattern) "$Name (threw: $msg)"
}
function Read-Text([string]$Relative) { return [IO.File]::ReadAllText((Join-Path $repo $Relative)) }
# Runs a script file in a child process of the same PowerShell edition. Returns exit code and output.
function Invoke-Child([string]$File, [string[]]$Arguments) {
    $exe = if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh' } else { 'powershell' }
    $old = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'   # stderr of the child is output here, not an error of this script
    try { $o = & $exe -NoProfile -File $File @Arguments 2>&1 | Out-String }
    finally { $ErrorActionPreference = $old }
    return [pscustomobject]@{ Exit = $LASTEXITCODE; Output = $o }
}

. (Join-Path $PSScriptRoot 'ReleaseCommon.ps1')
. (Join-Path $PSScriptRoot 'Get-ReleaseVersion.ps1')
. (Join-Path $PSScriptRoot 'Wait-NuGetIndex.ps1')
. (Join-Path $PSScriptRoot 'New-ConsumerSmoke.ps1')
. (Join-Path $PSScriptRoot 'Test-Packages.ps1')
. (Join-Path $PSScriptRoot 'Test-TemplatePackage.ps1')

$temp = Join-Path ([IO.Path]::GetTempPath()) ('mcptasks-release-selftest-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $temp | Out-Null
try {

Write-Host '== the minimum release version (CLD-030)'
Assert-True ($script:MinimumReleaseVersion -ceq '1.0.0-preview.1') 'the minimum is 1.0.0-preview.1'
$constHits = @(Get-ChildItem $PSScriptRoot -Filter *.ps1 | Where-Object { ([IO.File]::ReadAllText($_.FullName)) -match 'MinimumReleaseVersion\s*=' })
Assert-True ($constHits.Count -eq 1 -and $constHits[0].Name -eq 'ReleaseCommon.ps1') 'the minimum is defined in one place only'

Write-Host '== SemVer parsing and precedence'
foreach ($ok in '1.0.0', '0.0.0-local.1', '1.0.0-preview.1', '10.20.30', '1.0.0-rc.1', '1.0.0-0', '1.0.0-x-y.z') { Assert-True ($null -ne (ConvertFrom-SemVer $ok)) "parses $ok" }
foreach ($bad in '1.0', '01.0.0', '1.0.0.0', '1.0.0-', '1.0.0-01', 'latest', '', '1.0.0-pre..1', ' 1.0.0', '1.0.0 ', '1.0.0-a_b', '1,0,0') { Assert-True ($null -eq (ConvertFrom-SemVer $bad)) "rejects '$bad'" }
function Cmp([string]$a, [string]$b) { return (Compare-SemVer (ConvertFrom-SemVer $a) (ConvertFrom-SemVer $b)) }
Assert-True ((Cmp '1.0.0-alpha' '1.0.0-alpha.1') -eq -1) 'alpha < alpha.1'
Assert-True ((Cmp '1.0.0-alpha.1' '1.0.0-alpha.beta') -eq -1) 'numeric < alphanumeric'
Assert-True ((Cmp '1.0.0-beta' '1.0.0-beta.2') -eq -1) 'beta < beta.2'
Assert-True ((Cmp '1.0.0-beta.2' '1.0.0-beta.11') -eq -1) 'beta.2 < beta.11 (numeric)'
Assert-True ((Cmp '1.0.0-beta.11' '1.0.0-rc.1') -eq -1) 'beta.11 < rc.1'
Assert-True ((Cmp '1.0.0-rc.1' '1.0.0') -eq -1) 'rc.1 < release'
Assert-True ((Cmp '1.0.0-preview.9' '1.0.0-preview.10') -eq -1) 'preview.9 < preview.10'
Assert-True ((Cmp '1.0.0-beta.9' '1.0.0-preview.1') -eq -1) 'beta < preview (ASCII order)'
Assert-True ((Cmp '1.0.0-preview.1' '1.0.0-preview.1') -eq 0) 'equal'
Assert-True ((Cmp '99999999999999999999.0.0' '1.0.0') -eq 1) 'very large numbers do not overflow'

Write-Host '== release version of a tag or an input (CLD-030)'
foreach ($t in 'v1.0.0-preview.1', 'v1.0.0-preview.2', 'v1.0.0-preview.10', 'v1.0.0-rc.1', 'v1.0.0', 'v1.2.3', 'v2.0.0-beta.1', 'refs/tags/v1.0.0-preview.1') {
    $r = Resolve-ReleaseVersion -Tag $t -Version ''
    Assert-True ($r.Tag -ceq ('v' + $r.Version)) "accepts tag $t"
}
Assert-True ((Resolve-ReleaseVersion -Tag 'v1.0.0-preview.1' -Version '').IsPrerelease) 'preview.1 is a prerelease'
Assert-True (-not (Resolve-ReleaseVersion -Tag 'v1.0.0' -Version '').IsPrerelease) '1.0.0 is not a prerelease'
Assert-True ((Resolve-ReleaseVersion -Tag '' -Version '1.0.0-preview.1').Tag -ceq 'v1.0.0-preview.1') 'the input form gives the tag'
Assert-True ((Resolve-ReleaseVersion -Tag '' -Version 'v1.0.0').Version -ceq '1.0.0') 'the input form may carry one leading v'
foreach ($low in 'v0.0.1', 'v0.1.0', 'v0.9.9', 'v0.0.0-local.1', 'v1.0.0-alpha.1', 'v1.0.0-alpha', 'v1.0.0-beta.1', 'v1.0.0-beta.99', 'v1.0.0-preview.0', 'v1.0.0-preview', 'v1.0.0-0', 'v1.0.0-1', 'v0.1.0-rc.1') {
    Assert-Throws { Resolve-ReleaseVersion -Tag $low -Version '' } 'lower than the minimum' "refuses $low (below the minimum)"
}
Assert-Throws { Resolve-ReleaseVersion -Tag '' -Version '0.0.0-local.1' } 'lower than the minimum' 'refuses the local rehearsal version 0.0.0-local.1'
foreach ($bad in '1.0.0', 'V1.0.0', 'v1.0', 'v01.0.0', 'v1.0.0.0', 'v1.0.0+build.5', 'v1.0.0-', 'v1.0.0-01', 'vlatest', 'v', '', 'v1.0.0-pre..1', 'v 1.0.0', 'release-1.0.0') {
    Assert-Throws { Resolve-ReleaseVersion -Tag $bad -Version '' } 'Give exactly one|must start|strict SemVer|build metadata' "refuses malformed tag '$bad'"
}
Assert-Throws { Resolve-ReleaseVersion -Tag 'v1.0.0' -Version '1.0.0' } 'exactly one' 'tag and version together are refused'
Assert-Throws { Resolve-ReleaseVersion -Tag '' -Version '' } 'exactly one' 'neither tag nor version is refused'

Write-Host '== CHANGELOG section'
$log = "# Changelog`n`n## [Unreleased]`n`n- next thing`n`n## [1.0.0-preview.1] - 2026-12-31`n`n### Added`n- first thing`n- second thing`n`n## [0.9.0]`n- old`n`n[1.0.0-preview.1]: https://example.invalid/x`n"
$sec = Get-ChangelogSection $log '1.0.0-preview.1'
Assert-True ($sec -match 'first thing' -and $sec -match 'second thing' -and $sec -notmatch 'old' -and $sec -notmatch 'next thing' -and $sec -notmatch 'example\.invalid') 'the section stops at the next heading'
Assert-True ($null -eq (Get-ChangelogSection $log '1.0.0')) 'a missing section is null'
Assert-True ($null -eq (Get-ChangelogSection "## [1.0.0-preview.1]`n`n## [0.1.0]`n- x" '1.0.0-preview.1')) 'an empty section is null'
Assert-True ($null -eq (Get-ChangelogSection $log '1.0.0-preview.10')) 'a version prefix does not match another version'
$logFile = Join-Path $temp 'CHANGELOG.md'
[IO.File]::WriteAllText($logFile, $log)
$notes = Join-Path $temp 'notes.md'
$c = Invoke-Child (Join-Path $PSScriptRoot 'Get-ReleaseVersion.ps1') @('-Tag', 'v1.0.0-preview.1', '-ChangelogPath', $logFile, '-NotesFile', $notes)
Assert-True ($c.Exit -eq 0 -and (Test-Path $notes) -and ([IO.File]::ReadAllText($notes) -match 'first thing')) 'the script succeeds and writes the notes'
$c = Invoke-Child (Join-Path $PSScriptRoot 'Get-ReleaseVersion.ps1') @('-Tag', 'v1.0.0-preview.3', '-ChangelogPath', $logFile)
Assert-True ($c.Exit -ne 0 -and $c.Output -match 'no non-empty section') 'the script fails without a CHANGELOG section'
$c = Invoke-Child (Join-Path $PSScriptRoot 'Get-ReleaseVersion.ps1') @('-Tag', 'v0.9.0', '-ChangelogPath', $logFile)
Assert-True ($c.Exit -ne 0 -and $c.Output -match 'lower than the minimum') 'the script fails below the minimum even with a CHANGELOG section'

Write-Host '== stable and preview releases (CLD-030, CLD-033)'
$stableLog = "# Changelog`n`n## [Unreleased]`n`n## [1.0.0] - 2027-01-15`n`n### Added`n- stable thing`n`n## [1.0.0-preview.2] - 2026-12-13`n- p`n"
$stableFile = Join-Path $temp 'CHANGELOG-stable.md'
[IO.File]::WriteAllText($stableFile, $stableLog)
$stableOut = Join-Path $temp 'gh-output-stable.txt'
$env:GITHUB_OUTPUT = $stableOut
try { $c = Invoke-Child (Join-Path $PSScriptRoot 'Get-ReleaseVersion.ps1') @('-Tag', 'v1.0.0', '-ChangelogPath', $stableFile, '-GitHubOutput') }
finally { Remove-Item Env:GITHUB_OUTPUT -ErrorAction SilentlyContinue }
$out = [IO.File]::ReadAllText($stableOut)
Assert-True ($c.Exit -eq 0 -and $out -match 'version=1\.0\.0\b' -and $out -match 'tag=v1\.0\.0\b' -and $out -match 'prerelease=false') 'a stable tag v1.0.0 is accepted, prerelease=false, tag v1.0.0'
$previewOut = Join-Path $temp 'gh-output-preview.txt'
$env:GITHUB_OUTPUT = $previewOut
try { $c = Invoke-Child (Join-Path $PSScriptRoot 'Get-ReleaseVersion.ps1') @('-Version', '1.0.0-preview.2', '-ChangelogPath', $stableFile, '-GitHubOutput') }
finally { Remove-Item Env:GITHUB_OUTPUT -ErrorAction SilentlyContinue }
$out = [IO.File]::ReadAllText($previewOut)
Assert-True ($c.Exit -eq 0 -and $out -match 'version=1\.0\.0-preview\.2' -and $out -match 'prerelease=true') 'a preview version is accepted, prerelease=true'
$c = Invoke-Child (Join-Path $PSScriptRoot 'Get-ReleaseVersion.ps1') @('-Tag', 'v1.0', '-ChangelogPath', $stableFile)
Assert-True ($c.Exit -ne 0 -and $c.Output -match 'strict SemVer') 'a malformed tag (v1.0) is refused'
$c = Invoke-Child (Join-Path $PSScriptRoot 'Get-ReleaseVersion.ps1') @('-Version', '1.0.0.0', '-ChangelogPath', $stableFile)
Assert-True ($c.Exit -ne 0 -and $c.Output -match 'strict SemVer') 'a four-part version is refused'
$undated = "# Changelog`n`n## [1.0.0]`n- x`n"
$undatedFile = Join-Path $temp 'CHANGELOG-undated.md'; [IO.File]::WriteAllText($undatedFile, $undated)
$c = Invoke-Child (Join-Path $PSScriptRoot 'Get-ReleaseVersion.ps1') @('-Tag', 'v1.0.0', '-ChangelogPath', $undatedFile)
Assert-True ($c.Exit -ne 0 -and $c.Output -match 'must carry a date') 'a stable release needs a dated CHANGELOG section'
$unrel = "# Changelog`n`n## [Unreleased]`n- pending`n`n## [1.0.0] - 2027-01-15`n- x`n"
$unrelFile = Join-Path $temp 'CHANGELOG-unrel.md'; [IO.File]::WriteAllText($unrelFile, $unrel)
$c = Invoke-Child (Join-Path $PSScriptRoot 'Get-ReleaseVersion.ps1') @('-Tag', 'v1.0.0', '-ChangelogPath', $unrelFile)
Assert-True ($c.Exit -ne 0 -and $c.Output -match 'Unreleased') 'a stable release refuses entries left under Unreleased'
$c = Invoke-Child (Join-Path $PSScriptRoot 'Get-ReleaseVersion.ps1') @('-Tag', 'v1.0.0-preview.1', '-ChangelogPath', $logFile)
Assert-True ($c.Exit -eq 0) 'a preview release is not held to the stable CHANGELOG rules (Unreleased entries allowed)'
Assert-True ((Get-StableChangelogProblems $stableLog '1.0.0').Count -eq 0) 'a dated section and an empty Unreleased pass'
Assert-True ((Compare-SemVer (ConvertFrom-SemVer '1.0.0') (ConvertFrom-SemVer $script:MinimumReleaseVersion)) -eq 1) '1.0.0 is above the minimum release version'
Assert-True (Test-VersionInIndex '{"versions":["1.0.0-preview.2","1.0.0"]}' '1.0.0') 'the flat container lookup finds a stable version'
Assert-True (-not (Test-VersionInIndex '{"versions":["1.0.0-preview.2"]}' '1.0.0')) 'a prerelease does not satisfy the stable version'

Write-Host '== nuget.org index helpers (no network)'
Assert-True ((Get-FlatContainerUrl 'McpTasks.Durable') -ceq 'https://api.nuget.org/v3-flatcontainer/mcptasks.durable/index.json') 'flat container URL is lower case'
Assert-True (Test-VersionInIndex '{"versions":["0.9.0","1.0.0-preview.1"]}' '1.0.0-preview.1') 'a listed version is found'
Assert-True (Test-VersionInIndex '{"versions":["1.0.0-PREVIEW.1"]}' '1.0.0-preview.1') 'version compare ignores case'
Assert-True (-not (Test-VersionInIndex '{"versions":["1.0.0-preview.10"]}' '1.0.0-preview.1')) 'a prefix is not a match'
Assert-True (-not (Test-VersionInIndex '' '1.0.0')) 'an empty index (package not found) lists nothing'
Assert-True (-not (Test-VersionInIndex '{}' '1.0.0')) 'an index without versions lists nothing'
$c = Invoke-Child (Join-Path $PSScriptRoot 'Wait-NuGetIndex.ps1') @('-Version', '1.0.0-preview.1', '-Mode', 'Present', '-DryRun')
Assert-True ($c.Exit -eq 0 -and ([regex]::Matches($c.Output, '\[dry-run\]')).Count -eq 5) 'dry run names the five packages and reads nothing'
Assert-True ($c.Output -match 'mcptasks\.durable\.azureservicebus/') 'dry run names the Service Bus package'

Write-Host '== consumer smoke project'
$files = New-ConsumerSmokeFiles -Version '1.0.0-preview.1' -Source 'https://api.nuget.org/v3/index.json' -PackageIds $script:SymbolPackageIds
Assert-True ($files['Consumer.csproj'] -match 'Include="McpTasks.Durable.SqlServer" Version="\[1\.0\.0-preview\.1\]"') 'exact version references'
foreach ($id in $script:PackageIds) {
    Assert-True ($files['Consumer.csproj'] -match ('Include="' + [regex]::Escape($id) + '" Version="\[1\.0\.0-preview\.1\]"')) "the consumer references $id by exact version"
}
Assert-True ($files['Program.cs'] -match 'nameof\(AzureServiceBusServiceCollectionExtensions\.AddMcpTasksAzureServiceBus\)') 'the consumer compiles against the Service Bus public API'
Assert-True ($files['Program.cs'] -notmatch '\.AddMcpTasksAzureServiceBus\(' -and $files['Program.cs'] -notmatch 'TokenCredential') 'the consumer never calls Service Bus (compile only, no connection)'
Assert-True ($files['Consumer.csproj'] -notmatch 'McpTasks.Templates') 'the template package is not referenced (deferred)'
Assert-True ($files['NuGet.config'] -match '<clear />') 'the feed configuration clears inherited sources'
$smokeDir = Join-Path $temp 'smoke'
$c = Invoke-Child (Join-Path $PSScriptRoot 'New-ConsumerSmoke.ps1') @('-OutputDir', $smokeDir, '-Version', '1.0.0-preview.1', '-Build', '-DryRun')
Assert-True ($c.Exit -eq 0 -and -not (Test-Path $smokeDir)) 'dry run writes nothing'

Write-Host '== package validation (CLD-035)'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
function New-FakePackage([string]$Dir, [string]$Id, [string]$Version, [hashtable]$Opt, [string]$Ext = 'nupkg') {
    $license = '<license type="expression">MIT</license>'; if ($Opt.NoLicense) { $license = '' }
    $readme = '<readme>README.md</readme>'; if ($Opt.NoReadme) { $readme = '' }
    $repo = '<repository type="git" url="https://example.invalid/r.git" commit="0123456789abcdef0123456789abcdef01234567" />'
    if ($Opt.NoRepoUrl) { $repo = '<repository type="git" />' }
    $desc = 'A description.'; if ($Opt.NoDescription) { $desc = 'Package Description' }
    $deps = ''; if ($Opt.Deps) { $deps = '<dependencies><group targetFramework="net10.0">' + $Opt.Deps + '</group></dependencies>' }
    $extra = ''; if ($Opt.NuspecExtra) { $extra = $Opt.NuspecExtra }
    $spec = '<?xml version="1.0"?><package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata>' +
        "<id>$Id</id><version>$Version</version><authors>Someone</authors><description>$desc</description><tags>mcp</tags>" +
        "$license$readme$repo$deps$extra</metadata></package>"
    $path = Join-Path $Dir "$Id.$Version.$Ext"
    $fs = [IO.File]::Open($path, [IO.FileMode]::Create)
    $zip = New-Object IO.Compression.ZipArchive($fs, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $entries = @{ "$Id.nuspec" = $spec; 'README.md' = 'readme'; 'lib/net10.0/x.dll' = 'x' }
        if ($Opt.Entries) { foreach ($k in $Opt.Entries.Keys) { $entries[$k] = $Opt.Entries[$k] } }
        foreach ($k in $entries.Keys) {
            $e = $zip.CreateEntry($k)
            $w = New-Object IO.StreamWriter($e.Open())
            $w.Write($entries[$k]); $w.Dispose()
        }
    }
    finally { $zip.Dispose(); $fs.Dispose() }
}
function New-FakeSet([string]$Name, [string]$Version, [hashtable]$Override = @{}, [string[]]$SkipSymbols = @(), [string[]]$Skip = @()) {
    $dir = Join-Path $temp $Name
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    foreach ($id in $script:PackageIds) {
        if ($Skip -contains $id) { continue }
        $opt = @{}
        if ($script:ProviderPackageIds -ccontains $id) { $opt.Deps = "<dependency id=`"McpTasks.Durable`" version=`"[$Version]`" />" }
        if ($Override.ContainsKey($id)) { foreach ($k in $Override[$id].Keys) { $opt[$k] = $Override[$id][$k] } }
        New-FakePackage $dir $id $Version $opt
        if ($script:SymbolPackageIds -contains $id -and $SkipSymbols -notcontains $id) { New-FakePackage $dir $id $Version @{} 'snupkg' }
    }
    return $dir
}
function Test-Folder([string]$Dir, [string]$Version = '', [bool]$Local = $false) {
    $p = @(Get-ChildItem $Dir -File | Where-Object { $_.Name -like '*.nupkg' -and $_.Name -notlike '*.snupkg' } | ForEach-Object { Read-PackageFile $_.FullName })
    $s = @(Get-ChildItem $Dir -File | Where-Object { $_.Name -like '*.snupkg' } | ForEach-Object { [pscustomobject]@{ Path = $_.FullName } })
    return (Test-PackageSet -Packages $p -Symbols $s -ExpectedVersion $Version -Local $Local)
}
function Has-Problem($r, [string]$Pattern) { return (@($r.Problems | Where-Object { $_ -match $Pattern }).Count -gt 0) }

$v = '1.0.0-preview.1'
$r = Test-Folder (New-FakeSet 'good' $v) $v
Assert-True ($r.Problems.Count -eq 0) "a good set passes ($($r.Problems -join '; '))"
Assert-True (@($r.Notes | Where-Object { $_ -match 'exact' }).Count -eq 3) 'the notes report the dependency range of the three provider-style packages as exact'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'good2' $v) '1.0.0') 'not the expected') 'a different expected version fails'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'missing' $v @{} @() @('McpTasks.Conformance'))) 'missing package McpTasks.Conformance') 'a missing package fails'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'nosym' $v @{} @('McpTasks.Durable'))) 'missing symbols package McpTasks.Durable') 'a missing snupkg fails'
$d = New-FakeSet 'extra' $v; New-FakePackage $d 'McpTasks.Other' $v @{}
Assert-True (Has-Problem (Test-Folder $d) 'unexpected package McpTasks.Other') 'an extra package fails'
$d = New-FakeSet 'mixed' $v; New-FakePackage $d 'McpTasks.Conformance' '1.0.0-preview.2' @{}
Assert-True (Has-Problem (Test-Folder $d) 'different versions') 'mixed versions fail'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'lowver' '0.1.0')) 'lower than the minimum') 'a version below the minimum fails'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'nolic' $v @{ 'McpTasks.Conformance' = @{ NoLicense = $true } })) 'McpTasks.Conformance: no license') 'a missing license fails'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'nordm' $v @{ 'McpTasks.Conformance' = @{ NoReadme = $true } })) 'no readme') 'a missing readme fails'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'norepo' $v @{ 'McpTasks.Conformance' = @{ NoRepoUrl = $true } })) 'no repository url') 'a missing repository url fails'
Assert-True (-not (Has-Problem (Test-Folder (New-FakeSet 'norepo2' $v @{ 'McpTasks.Conformance' = @{ NoRepoUrl = $true } }) '' $true) 'repository')) 'a missing repository is allowed for the local rehearsal switch'
Assert-True (-not (Has-Problem (Test-Folder (New-FakeSet 'local' '0.0.0-local.1') '' $true) 'minimum')) 'the local rehearsal version is accepted with -Local'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'local2' '0.0.0-local.1') '' $false) 'lower than the minimum') 'the local rehearsal version is refused without -Local'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'local3' '0.1.0') '' $true) 'lower than the minimum') 'only 0.0.0-local.N is accepted with -Local'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'nodesc' $v @{ 'McpTasks.Conformance' = @{ NoDescription = $true } })) 'SDK default') 'the default description fails'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'open' $v @{ 'McpTasks.Durable.SqlServer' = @{ Deps = '<dependency id="McpTasks.Durable" version="1.0.0-preview.1" />' } })) 'expected the exact range') 'an open provider range fails'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'opensb' $v @{ 'McpTasks.Durable.AzureServiceBus' = @{ Deps = '<dependency id="McpTasks.Durable" version="1.0.0-preview.1" />' } })) 'McpTasks.Durable.AzureServiceBus: the dependency on McpTasks.Durable') 'an open Service Bus range fails'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'nocoresb' $v @{ 'McpTasks.Durable.AzureServiceBus' = @{ Deps = '<dependency id="Azure.Messaging.ServiceBus" version="7.0.0" />' } })) 'McpTasks.Durable.AzureServiceBus: no dependency on McpTasks.Durable') 'a Service Bus package without the core dependency fails'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'missingsb' $v @{} @() @('McpTasks.Durable.AzureServiceBus'))) 'missing package McpTasks.Durable.AzureServiceBus') 'a missing Service Bus package fails'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'nosymsb' $v @{} @('McpTasks.Durable.AzureServiceBus'))) 'missing symbols package McpTasks.Durable.AzureServiceBus') 'a missing Service Bus snupkg fails'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'nocore' $v @{ 'McpTasks.Durable.PostgreSql' = @{ Deps = '<dependency id="Npgsql" version="9.0.0" />' } })) 'no dependency on McpTasks.Durable') 'a provider without the core dependency fails'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'driver' $v @{ 'McpTasks.Durable' = @{ Deps = '<dependency id="Npgsql" version="9.0.0" />' } })) 'database driver') 'a driver in the core package fails'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'claude' $v @{ 'McpTasks.Durable' = @{ Entries = @{ 'Hosting/CLAUDE.md' = 'x' } } })) 'CLAUDE.md') 'CLAUDE.md in a package fails'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'contracts' $v @{ 'McpTasks.Durable' = @{ Entries = @{ 'content/Hosting/Contracts/README.md' = 'x' } } })) 'Contracts/README.md') 'Contracts/README.md in a package fails'
Assert-True (Has-Problem (Test-Folder (New-FakeSet 'path' $v @{ 'McpTasks.Conformance' = @{ NuspecExtra = '<releaseNotes>D:\a\work\src\x</releaseNotes>' } })) 'absolute path') 'an absolute build path in the nuspec fails'
$d = New-FakeSet 'stray' $v; [IO.File]::WriteAllText((Join-Path $d 'notes.txt'), 'x')
$cs = Invoke-Child (Join-Path $PSScriptRoot 'Test-Packages.ps1') @('-Folder', $d)
Assert-True ($cs.Exit -eq 1 -and $cs.Output -match 'unexpected file') 'the script fails for a stray file in the folder'
$cs = Invoke-Child (Join-Path $PSScriptRoot 'Test-Packages.ps1') @('-Folder', (Join-Path $temp 'good'), '-Version', $v)
Assert-True ($cs.Exit -eq 0 -and $cs.Output -match 'OK') 'the script exits 0 for a good folder'

Write-Host '== release.yml (CLD-029 to CLD-033)'
$rel = Read-Text '.github/workflows/release.yml'
Assert-True ($rel -match '(?m)^\s*push:\s*\r?\n\s*tags:\s*\r?\n\s*- ''v\*\.\*\.\*''') 'triggered by v*.*.* tags'
Assert-True ($rel -match '(?m)^\s*workflow_dispatch:' -and $rel -match 'dryRun:') 'workflow_dispatch with dryRun'
Assert-True ($rel -notmatch '(?m)^\s*pull_request(_target)?\s*:') 'no pull_request trigger'
Assert-True ($rel -match 'group: release' -and $rel -match 'cancel-in-progress: false') 'concurrency group release, no cancel'
Assert-True ($rel -match '(?m)^permissions:\s*\r?\n\s*contents: read') 'default permissions are read-only'
Assert-True ($rel -match 'environment: nuget-publish') 'publish uses the environment nuget-publish'
Assert-True ($rel -match 'NuGet/login@[0-9a-f]{40}' -and $rel -match 'vars\.NUGET_USER') 'trusted publishing through NuGet/login with vars.NUGET_USER'
Assert-True ($rel -cnotmatch '\$\{\{\s*secrets\.') 'no repository or environment secret is used'
Assert-True ($rel -match 'steps\.login\.outputs\.NUGET_API_KEY') 'the only NuGet key is the short-lived output of NuGet/login'
Assert-True ($rel -match '--skip-duplicate') 'push uses --skip-duplicate'
Assert-True ($rel -match 'p:RepositoryUrl=\$\{\{ github\.server_url \}\}/\$\{\{ github\.repository \}\}' -and $rel -match 'p:RepositoryCommit=\$\{\{ github\.sha \}\}') 'repository url and commit come from the github context'
Assert-True ($rel -notmatch 'https://github\.com/[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+') 'no repository URL is hard-coded'
Assert-True ($rel -match 'RELEASE_REQUIRE_AZURE_EVIDENCE' -and $rel -match 'RELEASE_ATTEST' -and $rel -match 'released without Azure evidence') 'evidence and attestation switches, prominent warning'
Assert-True ($rel -match 'repository\.fork') 'never runs for forks'
Assert-True ($rel -match "github\.event_name == 'push'" -and $rel -match "publish == 'true'") 'publish runs only for a pushed tag'
Assert-True ($rel -match 'PRERELEASE" = "true"\ \]; then flag="--prerelease"; else flag="--latest"') 'the GitHub release is flagged pre-release for a prerelease version and latest for a stable one'
Assert-True ($rel -match 'prerelease: \$\{\{ steps\.version\.outputs\.prerelease \}\}') 'validate outputs the prerelease flag'
Assert-True ($rel -match 'merge-base --is-ancestor') 'the commit must be reachable from main'
Assert-True ($rel -match 'Wait-NuGetIndex\.ps1 -Version \$env:VERSION -Mode Absent' -and $rel -match 'Mode Present') 'nuget.org checks before and after publishing'
Assert-True (([regex]::Matches($rel, 'id-token: write')).Count -eq 1) 'id-token: write only once (publish; the attestation runs there, on the files that were tested)'
Assert-True (([regex]::Matches($rel, 'attestations: write')).Count -eq 1) 'attestations: write only once (publish)'
Assert-True ($rel -match 'Test-NoSecrets\.ps1') 'validate runs the secret scan'
Assert-True (([regex]::Matches($rel, 'contents: write')).Count -eq 1) 'contents: write only once (github-release)'
$jobsAt = $rel.IndexOf("`njobs:")
$blocks = [regex]::Split($rel.Substring($jobsAt), '(?m)^  (?=[a-z0-9-]+:\s*$)') | Select-Object -Skip 1
$names = @($blocks | ForEach-Object { (($_ -split "`n")[0]).Trim().TrimEnd(':') })
Assert-True (($names -join ',') -ceq 'validate,build-test,evidence,publish,verify-published,github-release') "jobs: $($names -join ', ')"
foreach ($b in $blocks) {
    $jn = (($b -split "`n")[0]).Trim().TrimEnd(':')
    Assert-True ($b -match 'timeout-minutes:') "job $jn has timeout-minutes"
    if ($jn -eq 'publish') { Assert-True ($b -match 'id-token: write' -and $b -notmatch 'contents: write') 'publish: id-token only' }
    if ($jn -eq 'github-release') { Assert-True ($b -match 'contents: write' -and $b -notmatch 'id-token') 'github-release: contents write only' }
    if ($jn -eq 'publish') { Assert-True ($b -notmatch 'dotnet (build|pack)' -and $b -match 'download-artifact') 'publish downloads and never rebuilds' }
}
foreach ($f in Get-ChildItem (Join-Path $repo '.github/workflows') -Filter *.yml) {
    $t = [IO.File]::ReadAllText($f.FullName)
    Assert-True ($t -notmatch '(?m)^\s*pull_request_target\s*:') "$($f.Name): no pull_request_target"
}
$pr = Read-Text '.github/workflows/pr.yml'
Assert-True ($pr -match 'eng/azure/Test-AzureScripts\.ps1' -and $pr -match 'eng/release/Test-ReleaseScripts\.ps1') 'pr.yml runs the self-tests of eng/azure and eng/release'
Assert-True ($pr -match '(?m)^  secret-scan:' -and $pr -match 'Test-NoSecrets\.ps1 -SelfTest' -and $pr -match 'ghcr\.io/gitleaks/gitleaks:v\d' -and $pr -match 'fetch-depth: 0') 'pr.yml has the secret-scan job with the scanner, gitleaks over the full history'
Assert-True ($pr -cnotmatch '\$\{\{\s*secrets\.' -and $pr -notmatch 'azure/login') 'pr.yml still uses no secret and no Azure login'

Write-Host '== all workflow files are YAML (structure check by a simple parser, if available)'
$yamlOk = $true
foreach ($f in Get-ChildItem (Join-Path $repo '.github/workflows') -Filter *.yml) {
    $t = [IO.File]::ReadAllText($f.FullName)
    if ($t -match "`t") { $yamlOk = $false; Write-Host "  tab character in $($f.Name)" }
}
Assert-True $yamlOk 'no tab characters in the workflow files'

Write-Host '== release list: five packages, the template deferred (CLD-035)'
Assert-True ($script:PackageIds.Count -eq 5 -and $script:SymbolPackageIds.Count -eq 5) 'the release list holds exactly five packages, all with symbols'
Assert-True (($script:PackageIds -join ',') -ceq 'McpTasks.Durable,McpTasks.Durable.PostgreSql,McpTasks.Durable.SqlServer,McpTasks.Durable.AzureServiceBus,McpTasks.Conformance') 'the five ids are in dependency order'
Assert-True (($script:ProviderPackageIds -join ',') -ceq 'McpTasks.Durable.PostgreSql,McpTasks.Durable.SqlServer,McpTasks.Durable.AzureServiceBus') 'the three provider-style packages need the exact core range'
Assert-True (@($script:DeferredPackageIds).Count -eq 0) 'no package is deferred by name (the template is simply not in the list)'
Assert-True ($script:PackageIds -cnotcontains 'McpTasks.Templates') 'the template package is not in the release list'
Assert-True ($rel -notmatch 'McpTasks\.Templates' -and $rel -notmatch 'Test-TemplatePackage') 'release.yml names no template package'
$packLoop = [regex]::Match($rel, 'for p in ([^;\r\n]+); do')
Assert-True ($packLoop.Success -and (($packLoop.Groups[1].Value.Trim() -split '\s+' | ForEach-Object { $_ -replace '^src/', '' }) -join ',') -ceq ($script:PackageIds -join ',')) 'release.yml packs exactly the release list'
$pushLoop = [regex]::Match($rel, 'for id in ([^;\r\n]+); do')
Assert-True ($pushLoop.Success -and (($pushLoop.Groups[1].Value.Trim() -split '\s+') -join ',') -ceq ($script:PackageIds -join ',')) 'release.yml pushes exactly the release list, in dependency order'
Assert-True ($rel -notmatch '(?i)\bfour\b') 'release.yml does not count four packages'
$d = New-FakeSet 'tplunexpected' $v; New-FakePackage $d 'McpTasks.Templates' $v @{}
$r = Test-Folder $d
Assert-True (Has-Problem $r 'unexpected package McpTasks\.Templates: it is not in the release package list') 'a McpTasks.Templates nupkg appearing unexpectedly fails with a clear message'
Assert-True (Has-Problem $r 'expected exactly 5 \.nupkg files, found 6') 'the nupkg count must be exactly five'
$d = New-FakeSet 'symextra' $v; New-FakePackage $d 'McpTasks.Templates' $v @{} 'snupkg'
Assert-True (Has-Problem (Test-Folder $d) 'unexpected symbols package McpTasks\.Templates') 'an unexpected snupkg fails'

Write-Host '== dormant: template package (CLD-036, not in the release path until the template package is released)'
$tplDir = Join-Path $temp 'tpl'; New-Item -ItemType Directory -Force -Path $tplDir | Out-Null
New-FakePackage $tplDir 'McpTasks.Templates' $v @{ Entries = @{ 'content/mcp-tasks-server/.template.config/template.json' = '{"identity":"X.Server","name":"Server","shortName":"mcp-x"}' } }
$found = @(Get-PackageTemplates (Join-Path $tplDir "McpTasks.Templates.$v.nupkg"))
Assert-True ($found.Count -eq 1 -and $found[0].ShortName -ceq 'mcp-x' -and $found[0].Identity -ceq 'X.Server') 'templates are read from the package'
$cfg = New-LocalFeedConfig 'D:\feed'
Assert-True ($cfg -match 'pattern="McpTasks\.\*"' -and $cfg -match '<clear />') 'McpTasks.* is mapped to the local feed only'
$emptyTpl = Join-Path $temp 'tplempty'; New-Item -ItemType Directory -Force -Path $emptyTpl | Out-Null
New-FakePackage $emptyTpl 'McpTasks.Templates' $v @{}
$c = Invoke-Child (Join-Path $PSScriptRoot 'Test-TemplatePackage.ps1') @('-PackageFolder', $emptyTpl)
Assert-True ($c.Exit -eq 1 -and $c.Output -match 'holds no template') 'a package without a template fails (and installs nothing)'
Assert-True (@(Get-ChildItem ([IO.Path]::GetTempPath()) -Directory -Filter 'mcptasks-template-*' -ErrorAction SilentlyContinue).Count -eq 0) 'the template test removed its temporary directory'
$tt = Read-Text 'eng/release/Test-TemplatePackage.ps1'
Assert-True ($tt -match '--debug:custom-hive' -and $tt -match 'NUGET_PACKAGES') 'the template test uses an isolated hive and package cache'
Assert-True ($tt -match '(?i)DORMANT') 'the template test script says in its header that it is dormant'

}
finally { Remove-Item -Recurse -Force -Path $temp -ErrorAction SilentlyContinue }

Write-Host ''
Write-Host "Passed: $script:pass, failed: $script:fail"
if ($script:fail -gt 0) { exit 1 }
exit 0
