# Drift guard of the Azure developer guide (CLD-053): deploy/azure/SETUP.md must match what the scripts, the templates
# and the spec say, and no document of the repository may point at the unchecked-in local folder under docs.
# No Azure, no network; reads files only.
#
#   powershell -File eng/azure/Test-SetupDocs.ps1 [-Repo <repository root>]
#
# Exit 0 when everything agrees; otherwise it lists every difference and exits 1. Run by pr.yml (job
# script-self-tests) and by Test-AzureScripts.ps1, which also tests each check below on fixtures.
#
# Checks (each one is a function that returns the list of problems):
#   1. Paths: every eng/..., deploy/..., tests/..., samples/..., src/..., docs/... and .github/... path named in SETUP.md
#      exists (paths with a glob or a placeholder are skipped), and every NAME.ps1 named exists somewhere under eng,
#      deploy, tests, samples or .githooks.
#   2. Requirement IDs: every CLD-0nn named in SETUP.md exists in docs/specs/cloud.md.
#   3. Providers: the provider list (markers drift:providers) holds every Microsoft.* namespace of the resource
#      types in the Bicep templates (Microsoft.Resources and Microsoft.Authorization are built in and only need to be
#      named) and equals the list that Initialize-AzureCi.ps1 registers.
#   4. Section numbers: every "section N" of SETUP.md, and of the other files that cite it, points at an existing
#      numbered section.
#   5. Local folder: no Markdown document of the repository mentions the temporary folder under docs, which is not
#      checked in and may be deleted at any time.

[CmdletBinding()]
param([string]$Repo = '')

$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent }

# ---- helpers (pure) ----

function Get-DriftBlock([string]$Text, [string]$Name) {
    $m = [regex]::Match($Text, "(?s)<!--\s*drift:$([regex]::Escape($Name)):start\s*-->(.*?)<!--\s*drift:$([regex]::Escape($Name)):end\s*-->")
    if ($m.Success) { return $m.Groups[1].Value }
    return $null
}

# The folder that no document may mention, as a pattern for either separator.
$script:LocalDocsFolderPattern = '(?i)\bdocs[/\\]+tmp\b'

# Every *.md below $Root as paths relative to it (forward slashes). Folders that are not checked in are not entered.
function Get-RepoDocuments([string]$Root) {
    $skipNames = @('.git', '.secrets', '.state', 'local-scripts', 'artifacts', 'bin', 'obj', 'node_modules', 'TestResults')
    $skipPaths = @('docs/tmp', 'eng/inspector-e2e/reports')
    $found = New-Object System.Collections.Generic.List[string]
    $pending = New-Object System.Collections.Generic.Stack[object]
    $pending.Push(@((Get-Item -LiteralPath $Root).FullName, ''))
    while ($pending.Count -gt 0) {
        $dir = $pending.Pop()
        foreach ($item in Get-ChildItem -LiteralPath $dir[0] -Force -ErrorAction SilentlyContinue) {
            $rel = if ($dir[1]) { "$($dir[1])/$($item.Name)" } else { $item.Name }
            if ($item.PSIsContainer) {
                if ($skipNames -notcontains $item.Name -and $skipPaths -notcontains $rel) { $pending.Push(@($item.FullName, $rel)) }
            }
            elseif ($item.Extension -eq '.md') { $found.Add($rel) }
        }
    }
    return @($found | Sort-Object)
}

# ---- the checks ----

function Test-PathsExist([string]$SetupText, [string]$Repo) {
    $problems = @()
    $seen = @{}
    foreach ($m in [regex]::Matches($SetupText, '(?<![A-Za-z0-9_\-/])((?:eng|deploy|tests|samples|src|docs|\.github)[/\\][A-Za-z0-9_.\-/\\]*)')) {
        $p = $m.Groups[1].Value
        $next = if ($m.Index + $m.Length -lt $SetupText.Length) { $SetupText[$m.Index + $m.Length] } else { ' ' }
        if ($next -eq '*' -or $next -eq '<') { continue }
        $p = $p.TrimEnd('.', ',', ':', ';', ')')
        if ($p -match '\.\.\.') { continue }
        $p = $p -replace '\\', '/'
        if ($seen.ContainsKey($p)) { continue }
        $seen[$p] = $true
        if (-not (Test-Path -LiteralPath (Join-Path $Repo $p))) { $problems += "SETUP.md names the path '$p', which does not exist." }
    }
    $scriptDirs = @('eng', 'deploy', 'tests', 'samples', '.githooks') | ForEach-Object { Join-Path $Repo $_ } | Where-Object { Test-Path -LiteralPath $_ }
    $scriptNames = @{}
    foreach ($d in $scriptDirs) {
        Get-ChildItem -LiteralPath $d -Recurse -File -Filter '*.ps1' -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -notmatch '[\\/]node_modules[\\/]' } | ForEach-Object { $scriptNames[$_.Name] = $true }
    }
    foreach ($m in [regex]::Matches($SetupText, '(?<![A-Za-z0-9_.\-])([A-Za-z][A-Za-z0-9-]*\.ps1)\b')) {
        $n = $m.Groups[1].Value
        if (-not $scriptNames.ContainsKey($n) -and -not $seen.ContainsKey("script:$n")) {
            $seen["script:$n"] = $true
            $problems += "SETUP.md names the script '$n', which exists nowhere under eng, deploy, tests, samples or .githooks."
        }
    }
    return $problems
}

function Test-RequirementIds([string]$SetupText, [string]$SpecText) {
    $problems = @()
    $ids = @{}
    foreach ($m in [regex]::Matches($SpecText, '(?m)^\|\s*(CLD-\d{3})\s*\|')) { $ids[$m.Groups[1].Value] = $true }
    foreach ($m in ([regex]::Matches($SetupText, '\bCLD-\d{3}\b') | ForEach-Object { $_.Value } | Sort-Object -Unique)) {
        if (-not $ids.ContainsKey($m)) { $problems += "SETUP.md names $m, which is not a row of docs/specs/cloud.md." }
    }
    return $problems
}

function Test-ProviderList([string]$SetupText, [string[]]$BicepTexts, [string]$InitText) {
    $problems = @()
    $builtIn = @('Microsoft.Resources', 'Microsoft.Authorization')
    $derived = @{}
    foreach ($t in $BicepTexts) {
        foreach ($m in [regex]::Matches($t, "'(Microsoft\.[A-Za-z]+)/[A-Za-z/]+@")) { $derived[$m.Groups[1].Value] = $true }
    }
    $block = Get-DriftBlock $SetupText 'providers'
    if ($null -eq $block) { return @("SETUP.md has no provider list between '<!-- drift:providers:start -->' and '<!-- drift:providers:end -->'.") }
    $listed = @{}
    foreach ($m in [regex]::Matches($block, 'Microsoft\.[A-Za-z]+')) { $listed[$m.Value] = $true }
    foreach ($ns in ($derived.Keys | Sort-Object)) {
        if ($builtIn -contains $ns) {
            if (-not $SetupText.Contains($ns)) { $problems += "SETUP.md does not name the built-in provider $ns (used by the Bicep templates)." }
        }
        elseif (-not $listed.ContainsKey($ns)) { $problems += "The provider list of SETUP.md lacks $ns, which a Bicep template uses." }
    }
    $initList = @{}
    $im = [regex]::Match($InitText, '(?s)foreach \(\$ns in (.*?)\)\s*\{')
    if ($im.Success) { foreach ($m in [regex]::Matches($im.Groups[1].Value, "'(Microsoft\.[A-Za-z]+)'")) { $initList[$m.Groups[1].Value] = $true } }
    else { $problems += 'Initialize-AzureCi.ps1 has no provider registration loop.' }
    foreach ($ns in ($initList.Keys | Sort-Object)) { if (-not $listed.ContainsKey($ns)) { $problems += "SETUP.md lacks the provider $ns that Initialize-AzureCi.ps1 registers." } }
    foreach ($ns in ($listed.Keys | Sort-Object)) { if (-not $initList.ContainsKey($ns)) { $problems += "SETUP.md lists the provider $ns, which Initialize-AzureCi.ps1 does not register." } }
    return $problems
}

function Get-SectionNumbers([string]$Text) {
    $nums = @{}
    foreach ($m in [regex]::Matches($Text, '(?m)^##\s+(\d+)\.\s')) { $nums[[int]$m.Groups[1].Value] = $true }
    return $nums
}

function Test-SectionNumbers([string]$SetupText, [hashtable]$OtherFiles) {
    $problems = @()
    $nums = Get-SectionNumbers $SetupText
    foreach ($m in [regex]::Matches($SetupText, '\b[Ss]ections?\s+(\d+(?:\.\d+)?(?:\s*(?:,|and|to)\s*\d+(?:\.\d+)?)*)')) {
        foreach ($n in [regex]::Matches($m.Groups[1].Value, '\d+(?:\.\d+)?')) {
            $major = [int]($n.Value.Split('.')[0])
            if (-not $nums.ContainsKey($major)) { $problems += "SETUP.md refers to section $($n.Value), but it has no section $major." }
        }
    }
    foreach ($f in $OtherFiles.Keys) {
        foreach ($m in [regex]::Matches([string]$OtherFiles[$f], 'SETUP\.md[^\r\n]{0,80}?\bsections?\s+(\d+)')) {
            $major = [int]$m.Groups[1].Value
            if (-not $nums.ContainsKey($major)) { $problems += "$f cites SETUP.md section $major, which does not exist." }
        }
    }
    return $problems
}

# $Documents: a hashtable relative path -> text.
function Test-NoLocalDocsFolder([hashtable]$Documents) {
    $problems = @()
    foreach ($f in ($Documents.Keys | Sort-Object)) {
        $lines = [string]$Documents[$f] -split "`n"
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($lines[$i] -match $script:LocalDocsFolderPattern) {
                $problems += "$f line $($i + 1) mentions the temporary folder under docs, which is not checked in: state the fact itself or drop the reference."
            }
        }
    }
    return $problems
}

# ---- all checks on a repository ----

function Get-SetupDocProblems([string]$Repo) {
    $read = { param($rel) [IO.File]::ReadAllText((Join-Path $Repo $rel)) }
    $setup = & $read 'deploy/azure/SETUP.md'
    $bicep = @(Get-ChildItem (Join-Path $Repo 'deploy/azure') -Recurse -Filter '*.bicep' | ForEach-Object { [IO.File]::ReadAllText($_.FullName) })
    $others = @{}
    $citing = @('docs/specs/cloud.md', 'docs/README.md', 'README.md', 'CONTRIBUTING.md', 'SECURITY.md', 'deploy/README.md', 'deploy/azure/CLAUDE.md', 'docs/known-issues.md')
    foreach ($rel in $citing) { if (Test-Path -LiteralPath (Join-Path $Repo $rel)) { $others[$rel] = & $read $rel } }
    foreach ($d in 'eng', '.github') {
        foreach ($f in Get-ChildItem (Join-Path $Repo $d) -Recurse -File -ErrorAction SilentlyContinue | Where-Object { $_.FullName -notmatch '[\\/](node_modules|reports|\.state)[\\/]' -and $_.Extension -in '.ps1', '.yml', '.md' }) {
            $others[$f.FullName.Substring($Repo.Length).TrimStart('\', '/')] = [IO.File]::ReadAllText($f.FullName)
        }
    }
    $documents = @{}
    foreach ($rel in Get-RepoDocuments $Repo) { $documents[$rel] = & $read $rel }
    $problems = @()
    $problems += @(Test-PathsExist $setup $Repo)
    $problems += @(Test-RequirementIds $setup (& $read 'docs/specs/cloud.md'))
    $problems += @(Test-ProviderList $setup $bicep (& $read 'eng/azure/Initialize-AzureCi.ps1'))
    $problems += @(Test-SectionNumbers $setup $others)
    $problems += @(Test-NoLocalDocsFolder $documents)
    return @($problems | Where-Object { $_ })
}

if ($MyInvocation.InvocationName -ne '.') {
    $problems = @(Get-SetupDocProblems $Repo)
    if ($problems.Count -gt 0) {
        Write-Host "The Azure guide or the repository documents have drifted ($($problems.Count) problem(s)):"
        $problems | ForEach-Object { Write-Host "  - $_" }
        Write-Host 'Fix deploy/azure/SETUP.md (or the file named above), then run this script again.'
        exit 1
    }
    Write-Host 'deploy/azure/SETUP.md agrees with the scripts, templates and the spec; no document points at a folder that is not checked in.'
    exit 0
}
