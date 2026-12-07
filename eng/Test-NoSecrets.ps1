<#
.SYNOPSIS
  Looks for credentials in the files that would be committed. Exit code 0: none found; 1: findings.
.DESCRIPTION
  Layer 2 of three against checked-in credentials (layer 1: the ignore rules in .gitignore; layer 3: the same
  scan in the CI workflows). Used by the pre-commit hook (.githooks/pre-commit) and by CI.
  It never prints a secret: a finding shows file, line, rule and the first characters only.

  Which files: with git, every tracked or untracked file that is not ignored (what a commit could contain);
  with -Staged only the staged files; without git a directory walk that skips build output and the folders
  that .gitignore excludes.

  Placeholders are not findings: values in <angle brackets>, ${...}, $(...), {{...}}, %...%, or containing
  "example", "placeholder", "changeme", "your-", "xxxx". Known development defaults and test fixtures are
  allowed in .secretscan-allow (one rule per line: `path: <glob>` or `value: <exact text>`, `#` comments).
  Machine-specific paths (C:\Users\<name>) are reported as warnings and do not fail the run.
.PARAMETER Path      Repository root (default: the parent of this script's folder).
.PARAMETER Staged    Scan only the staged files (needs git).
.PARAMETER SelfTest  Run the scanner's own tests and exit.
#>
[CmdletBinding()]
param(
    [string]$Path,
    [switch]$Staged,
    [switch]$SelfTest
)
$ErrorActionPreference = 'Stop'
if (-not $Path) { $Path = Split-Path $PSScriptRoot -Parent }
$Path = (Resolve-Path $Path).Path

# Patterns are assembled from parts so that this file does not match itself.
$j = { param([string[]]$p) -join $p }
$rules = @(
    @{ Name = 'private key block';        Rx = (& $j '-----BEG', 'IN (RSA |EC |DSA |OPENSSH |PGP |ENCRYPTED )?PRIV', 'ATE KEY') }
    @{ Name = 'GitHub token';             Rx = (& $j '\bgh[pousr]', '_[A-Za-z0-9]{36,}\b') }
    @{ Name = 'GitHub fine-grained token'; Rx = (& $j '\bgithub', '_pat_[A-Za-z0-9_]{50,}') }
    @{ Name = 'NuGet API key';            Rx = (& $j '\boy', '2[a-z0-9]{43}\b') }
    @{ Name = 'Azure storage account key'; Rx = (& $j 'Account', 'Key=[A-Za-z0-9+/=]{40,}') }
    @{ Name = 'Azure shared access key';  Rx = (& $j 'SharedAccess', 'Key=[A-Za-z0-9+/=]{30,}') }
    @{ Name = 'SAS token signature';      Rx = (& $j '[?&]s', 'ig=[A-Za-z0-9%]{30,}') }
    @{ Name = 'Entra client secret';      Rx = (& $j '\b[A-Za-z0-9_~.-]{3}8', 'Q~[A-Za-z0-9_~.-]{30,}') }
    @{ Name = 'JSON web token';           Rx = (& $j '\bey', 'J[A-Za-z0-9_-]{10,}\.ey', 'J[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}') }
    @{ Name = 'AWS access key id';        Rx = (& $j '\b(AK', 'IA|AS', 'IA)[A-Z0-9]{16}\b') }
    @{ Name = 'password in a connection string'; Rx = '(?i)\b(?:password|pwd)=(?<v>[^;"''\s]+)'; Value = $true }
    @{ Name = 'credential assignment';    Rx = '(?i)\b(?:password|passwd|secret|api[_-]?key|access[_-]?key|client[_-]?secret|token)\b["'']?\s*[:=]\s*["''](?<v>[^"''\s]{12,})["'']'; Value = $true }
)
$placeholder = '(?i)(^[<{$%(:_]|\u2026|[>}%)]$|\$\{|\$\(|\{\{|example|placeholder|changeme|change-me|your-|your_|xxxx|\*\*\*|redacted|\.\.\.|^\w{0,3}$|secure|^null$|^true$|^false$|^\$)'
$pathRx = '(?i)(C:\\Users\\[A-Za-z0-9._-]+|(^|[\s"''=:(])/Users/[A-Za-z0-9._-]+|(^|[\s"''=:(])/home/[A-Za-z0-9._-]+)'
$binary = '\.(png|jpg|jpeg|gif|ico|pdf|zip|gz|nupkg|snupkg|dll|exe|pdb|woff2?|ttf|mp4|webm|trx|bin|lock|snk)$'
$skipDirs = '(^|/)(\.git|\.vs|\.secrets|bin|obj|node_modules|artifacts|TestResults|local-scripts|\.state|reports)(/|$)|^docs/tmp/|^eng/inspector-e2e/(reports|\.state)/'

function Read-Allow([string]$root) {
    $file = Join-Path $root '.secretscan-allow'
    $paths = @(); $values = @()
    if (Test-Path $file) {
        foreach ($l in Get-Content $file) {
            $t = $l.Trim()
            if (-not $t -or $t.StartsWith('#')) { continue }
            if ($t -match '^path:\s*(.+)$') { $paths += $Matches[1].Trim() }
            elseif ($t -match '^value:\s*(.+)$') { $values += $Matches[1].Trim() }
        }
    }
    [pscustomobject]@{ Paths = $paths; Values = $values }
}

function Get-FilesToScan([string]$root, [bool]$onlyStaged) {
    $git = Get-Command git -ErrorAction SilentlyContinue
    $inRepo = $false
    if ($git) {
        Push-Location $root
        $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
        try { $null = & git rev-parse --is-inside-work-tree 2>&1; $inRepo = ($LASTEXITCODE -eq 0) }
        finally { $ErrorActionPreference = $prev; Pop-Location }
    }
    if ($inRepo) {
        Push-Location $root
        try {
            if ($onlyStaged) { $names = & git diff --cached --name-only --diff-filter=ACMR }
            else { $names = & git ls-files --cached --others --exclude-standard }
        } finally { Pop-Location }
        return @($names | Where-Object { $_ } | ForEach-Object { $_.Replace('\', '/') })
    }
    if ($onlyStaged) { throw '-Staged needs a git repository.' }
    $rootLen = $root.TrimEnd('\', '/').Length + 1
    return @(Get-ChildItem -Path $root -Recurse -File -Force -ErrorAction SilentlyContinue |
        ForEach-Object { $_.FullName.Substring($rootLen).Replace('\', '/') } |
        Where-Object { $_ -notmatch $skipDirs })
}

function Invoke-Scan([string]$root, [bool]$onlyStaged) {
    $allow = Read-Allow $root
    $findings = New-Object System.Collections.Generic.List[object]
    $warnings = New-Object System.Collections.Generic.List[object]
    foreach ($rel in (Get-FilesToScan $root $onlyStaged)) {
        if ($rel -match $binary) { continue }
        if ($rel -match '^\.secretscan-allow$') { continue }
        if ($allow.Paths | Where-Object { $rel -like $_ }) { continue }
        $full = Join-Path $root $rel
        if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { continue }
        $item = Get-Item -LiteralPath $full -ErrorAction SilentlyContinue
        if (-not $item -or $item.Length -gt 2MB) { continue }
        $n = 0
        foreach ($line in [System.IO.File]::ReadLines($full, [System.Text.Encoding]::UTF8)) {
            $n++
            if ($line.Length -gt 4000) { continue }
            foreach ($r in $rules) {
                $m = [regex]::Match($line, $r.Rx)
                if (-not $m.Success) { continue }
                if ($r.Value -and $line -match "(?i)password\s+:'") { continue }   # psql variable reference, not a value
                $text = $m.Value
                if ($r.Value) {
                    $v = $m.Groups['v'].Value
                    if ($v -match $placeholder) { continue }
                    if ($allow.Values -contains $v) { continue }
                    $text = $v
                }
                $shown = if ($text.Length -gt 4) { $text.Substring(0, 4) + '...' } else { '...' }
                $findings.Add([pscustomobject]@{ File = $rel; Line = $n; Rule = $r.Name; Shown = $shown })
            }
            if ($line -match $pathRx) { $warnings.Add([pscustomobject]@{ File = $rel; Line = $n; Rule = 'machine-specific path' }) }
        }
    }
    [pscustomobject]@{ Findings = $findings; Warnings = $warnings }
}

function Test-Scanner {
    $dir = Join-Path ([IO.Path]::GetTempPath()) ('nosecrets-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $dir | Out-Null
    $state = @{ Fails = 0 }
    function Assert([bool]$ok, [string]$what) { if ($ok) { Write-Host "  ok   $what" } else { Write-Host "  FAIL $what" -ForegroundColor Red; $state.Fails++ } }
    try {
        $fake = @{
            'key.txt'   = (& $j '-----BEG', 'IN RSA PRIV', 'ATE KEY-----')
            'gh.txt'    = ('token ' + (& $j 'gh', 'p_') + ('a' * 36))
            'nuget.txt' = ('k=' + (& $j 'oy', '2') + ('a' * 43))
            'conn.txt'  = ('Server=x;Password=' + 'Rea1Passw0rd9')
            'assign.txt' = ('api_key = "' + ('Z' * 24) + '"')
            'jwt.txt'   = ((& $j 'ey', 'J') + ('a' * 12) + '.' + (& $j 'ey', 'J') + ('b' * 12) + '.' + ('c' * 12))
        }
        $clean = @{
            'ph1.txt' = 'Password=<your password>'
            'ph2.txt' = 'Password=${DB_PASSWORD};'
            'ph3.txt' = 'password: "changeme-please-1234"'
            'ok.txt'  = 'nothing to see here'
        }
        foreach ($k in $fake.Keys) { Set-Content -LiteralPath (Join-Path $dir $k) -Value $fake[$k] }
        foreach ($k in $clean.Keys) { Set-Content -LiteralPath (Join-Path $dir $k) -Value $clean[$k] }
        $res = Invoke-Scan $dir $false
        foreach ($k in $fake.Keys) { Assert ([bool]($res.Findings | Where-Object { $_.File -eq $k })) "detects $k" }
        foreach ($k in $clean.Keys) { Assert (-not ($res.Findings | Where-Object { $_.File -eq $k })) "ignores $k" }
        Assert (-not ($res.Findings | Where-Object { $_.Shown.Length -gt 7 })) 'never prints more than the first 4 characters'
        Set-Content -LiteralPath (Join-Path $dir '.secretscan-allow') -Value "# test`nvalue: Rea1Passw0rd9`npath: key.txt"
        $res2 = Invoke-Scan $dir $false
        Assert (-not ($res2.Findings | Where-Object { $_.File -in 'conn.txt', 'key.txt' })) 'allow file: value and path rules'
        Assert ([bool]($res2.Findings | Where-Object { $_.File -eq 'gh.txt' })) 'allow file does not hide other findings'
        Set-Content -LiteralPath (Join-Path $dir 'path.txt') -Value ('see ' + (& $j 'C:\Us', 'ers\someone\x'))
        $res3 = Invoke-Scan $dir $false
        Assert ([bool]($res3.Warnings | Where-Object { $_.File -eq 'path.txt' })) 'machine-specific path is a warning'
        Assert (-not ($res3.Findings | Where-Object { $_.File -eq 'path.txt' })) 'machine-specific path is not a finding'
    } finally { Remove-Item -Recurse -Force $dir -ErrorAction SilentlyContinue }
    return $state.Fails
}

if ($SelfTest) {
    Write-Host 'Scanner self-test'
    $f = Test-Scanner
    if ($f -eq 0) { Write-Host 'Self-test passed.'; exit 0 } else { Write-Host "$f self-test check(s) failed." -ForegroundColor Red; exit 1 }
}

$result = Invoke-Scan $Path ([bool]$Staged)
foreach ($w in $result.Warnings) { Write-Host ("WARN  {0}:{1}  {2}" -f $w.File, $w.Line, $w.Rule) -ForegroundColor Yellow }
foreach ($f in $result.Findings) { Write-Host ("FOUND {0}:{1}  {2}  ({3})" -f $f.File, $f.Line, $f.Rule, $f.Shown) -ForegroundColor Red }
if ($result.Findings.Count -gt 0) {
    Write-Host ''
    Write-Host "$($result.Findings.Count) possible credential(s). Remove them, move them to the place described in deploy/azure/SETUP.md (Credentials)," -ForegroundColor Red
    Write-Host 'and rotate any real one (a committed secret must be treated as leaked). A development default or a test fixture goes into .secretscan-allow.' -ForegroundColor Red
    exit 1
}
Write-Host ("No credentials found ({0} warning(s))." -f $result.Warnings.Count)
exit 0
