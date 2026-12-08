# Opens the run's SQL server for every public address the GitHub runner connects from (CLD-065).
#
#   powershell -File eng/azure/Open-RunnerFirewall.ps1 -RunId <id> -Phase fast [-DryRun]
#
# A hosted runner can leave through several public addresses, so the one rule `runner-<phase>` (the address
# api.ipify.org reports) does not cover every connection. The script opens fresh, non-pooled connections to
# the server, learns each refused address from the refusal text ("Client with IP address 'x' is not allowed"),
# adds `runner-<phase>-<n>` for it (at most 20 extra rules, IPv4 only, never a range, never 0.0.0.0) and keeps
# probing until 25 consecutive connections succeed or 6 minutes have passed. Rules die with the server.
# Called by New-RunDatabase.ps1 -ProbeEgress, i.e. before any test or migration connects from the runner.
# Needs `az login`, the run's deployment and `dotnet` (the probe is a tiny SqlClient program built in a
# temporary folder). The admin password is masked, passed in an environment variable and never printed.

[CmdletBinding()]
param(
    [string]$RunId = '',
    [string]$Phase = '',
    [int]$DeadlineMinutes = 6,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/AzureCommon.ps1"

# The IPv4 address named in a refusal ("Client with IP address '1.2.3.4' is not allowed to access the server"),
# or $null. Only a well-formed IPv4 address is returned.
function Get-RefusedAddress([string]$Message) {
    if (-not $Message) { return $null }
    $m = [regex]::Match($Message, "Client with IP address '(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})' is not allowed")
    if (-not $m.Success) { return $null }
    $octets = 1..4 | ForEach-Object { [int]$m.Groups[$_].Value }
    if (($octets | Where-Object { $_ -gt 255 })) { return $null }
    $ip = $octets -join '.'
    if ($ip -eq '0.0.0.0') { return $null }
    return $ip
}

function Get-RunnerRuleName([string]$Phase, [int]$Index) { return "runner-$Phase-$Index" }

# The decision loop. $Probe { param($Count, $Parallel) } returns objects with Ok and Message; $CreateRule { param($Name, $Ip) }
# creates one rule; $Clock returns the time; $Sleep { param($Seconds) } waits. All injectable for the self-test.
function Invoke-EgressUnblock {
    param(
        [Parameter(Mandatory)][string]$Phase,
        [Parameter(Mandatory)][scriptblock]$Probe,
        [Parameter(Mandatory)][scriptblock]$CreateRule,
        [string[]]$KnownAddresses = @(),
        [scriptblock]$Clock = { Get-Date },
        [scriptblock]$Sleep = { param($Seconds) Start-Sleep -Seconds $Seconds },
        [int]$DeadlineMinutes = 6, [int]$FirstBatch = 40, [int]$NextBatch = 30,
        [int]$Needed = 25, [int]$MaxRules = 20, [int]$Parallel = 8, [int]$PauseSeconds = 15
    )
    $start = & $Clock
    $known = New-Object 'System.Collections.Generic.HashSet[string]'
    foreach ($k in $KnownAddresses) { if ($k) { [void]$known.Add($k) } }
    $seen = New-Object 'System.Collections.Generic.List[string]'
    $rules = New-Object 'System.Collections.Generic.List[object]'
    $errors = New-Object 'System.Collections.Generic.List[string]'
    $state = @{ Consecutive = 0; Overflow = $false; Attempts = 0; Failures = 0 }

    $consume = {
        param($results)
        foreach ($r in @($results)) {
            $state.Attempts++
            if ($r.Ok) { $state.Consecutive++; continue }
            $state.Consecutive = 0
            $state.Failures++
            $ip = Get-RefusedAddress $r.Message
            if ($ip) {
                if (-not $seen.Contains($ip)) { $seen.Add($ip) }
                if (-not $known.Contains($ip)) {
                    if ($rules.Count -ge $MaxRules) { $state.Overflow = $true; continue }
                    $name = Get-RunnerRuleName $Phase ($rules.Count + 1)
                    & $CreateRule $name $ip
                    [void]$known.Add($ip)
                    $rules.Add([pscustomobject]@{ Name = $name; Address = $ip })
                }
            }
            elseif ($r.Message -and $errors.Count -lt 3) {
                $text = ([string]$r.Message) -replace '\s+', ' '
                if ($text.Length -gt 200) { $text = $text.Substring(0, 200) }
                if (-not $errors.Contains($text)) { $errors.Add($text) }
            }
        }
    }

    & $consume (& $Probe $FirstBatch $Parallel)
    $reason = $null
    while ($state.Consecutive -lt $Needed) {
        if ($state.Overflow) { $reason = "more than $MaxRules extra addresses were refused"; break }
        if (((& $Clock) - $start).TotalMinutes -ge $DeadlineMinutes) { $reason = "no $Needed consecutive connections within $DeadlineMinutes minutes"; break }
        & $Sleep $PauseSeconds
        & $consume (& $Probe $NextBatch $Parallel)
    }
    return [pscustomobject]@{
        Success = ($null -eq $reason)
        Reason  = $reason
        Rules   = $rules.ToArray()
        Seen    = $seen.ToArray()
        Errors  = $errors.ToArray()
        Attempts = $state.Attempts
        Failures = $state.Failures
    }
}

function Format-EgressSummary([object]$Result, [string]$Phase) {
    $lines = @("### Runner egress addresses ($Phase)", '')
    $lines += "Attempts: $($Result.Attempts), refused or failed: $($Result.Failures), result: $(if ($Result.Success) { 'ok' } else { 'FAILED: ' + $Result.Reason })"
    $lines += ''
    if ($Result.Rules.Count -eq 0) { $lines += 'No extra firewall rule was needed.' }
    else {
        $lines += '| Rule | Address |'
        $lines += '|---|---|'
        foreach ($r in $Result.Rules) { $lines += "| $($r.Name) | $($r.Address) |" }
    }
    if ($Result.Seen.Count -gt 0) { $lines += ''; $lines += "Refused addresses seen: $($Result.Seen -join ', ')" }
    if ($Result.Errors.Count -gt 0) { $lines += ''; $lines += "Other errors: $($Result.Errors -join ' | ')" }
    return ($lines -join "`n")
}

$script:ProbeSource = @'
using Microsoft.Data.SqlClient;
var cs = Environment.GetEnvironmentVariable("MCPTASKS_PROBE_CONNECTION") ?? "";
int count = int.Parse(args[0]), par = int.Parse(args[1]);
var lines = new string[count];
Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = par }, i =>
{
    try { using var c = new SqlConnection(cs); c.Open(); lines[i] = "OK"; }
    catch (Exception e) { lines[i] = "ERR " + e.Message.Replace('\r', ' ').Replace('\n', ' '); }
});
foreach (var l in lines) Console.WriteLine(l);
'@

function New-EgressProbeProject {
    $dir = Join-Path ([IO.Path]::GetTempPath()) ('mcptasks-egress-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $dir | Out-Null
    Set-Content -Path (Join-Path $dir 'egressprobe.csproj') -Encoding ascii -Value @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.Data.SqlClient" Version="6.1.7" />
  </ItemGroup>
</Project>
'@
    Set-Content -Path (Join-Path $dir 'Program.cs') -Encoding ascii -Value $script:ProbeSource
    & dotnet build $dir -c Release -o (Join-Path $dir 'out') --nologo -v q | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Building the connection probe failed.' }
    return $dir
}

# Real probe: one dotnet process, $Count fresh non-pooled connections, $Parallel at a time.
function Invoke-EgressProbeBatch([string]$ProbeDir, [int]$Count, [int]$Parallel) {
    $lines = & dotnet (Join-Path $ProbeDir 'out/egressprobe.dll') $Count $Parallel
    $out = @()
    foreach ($l in @($lines)) {
        if ($l -eq 'OK') { $out += [pscustomobject]@{ Ok = $true; Message = '' } }
        elseif ($l -like 'ERR *') { $out += [pscustomobject]@{ Ok = $false; Message = $l.Substring(4) } }
    }
    if ($out.Count -eq 0) { throw 'The connection probe produced no result.' }
    return $out
}

if ($MyInvocation.InvocationName -ne '.') {
    if (-not $RunId) { throw '-RunId is required.' }
    if ($Phase -cnotmatch '^[a-z0-9][a-z0-9-]{0,15}$') { throw "Invalid phase '$Phase'." }
    $n = Get-RunNames $RunId
    if ($DryRun) {
        Write-Host "[dry-run] probe $($n.SqlServer) with 40 then 30-connection batches (fresh, non-pooled); for each refused IPv4 address az sql server firewall-rule create --name runner-$Phase-<n> (at most 20); until 25 consecutive connections succeed or $DeadlineMinutes minutes pass"
        return
    }
    $outputs = Get-RunDeploymentOutputs $RunId
    $password = $outputs.sqlAdminPassword.value
    Write-Mask $password
    $conn = "Server=tcp:$($outputs.sqlServerFqdn.value),1433;User ID=$($outputs.sqlAdminLogin.value);Password=$password;Encrypt=True;TrustServerCertificate=False;Pooling=False;Connect Retry Count=0;Connection Timeout=30;"
    $probeDir = New-EgressProbeProject
    try {
        $env:MCPTASKS_PROBE_CONNECTION = $conn
        $result = Invoke-EgressUnblock -Phase $Phase -DeadlineMinutes $DeadlineMinutes -KnownAddresses @() `
            -Probe { param($c, $p) Invoke-EgressProbeBatch $probeDir $c $p } `
            -CreateRule {
                param($name, $ip)
                Write-Host "Refused address ${ip}: creating firewall rule $name"
                Invoke-Az -Arguments @('sql', 'server', 'firewall-rule', 'create', '--resource-group', $n.ResourceGroup,
                    '--server', $n.SqlServer, '--name', $name, '--start-ip-address', $ip, '--end-ip-address', $ip, '--output', 'none')
            }
    }
    finally {
        Remove-Item Env:MCPTASKS_PROBE_CONNECTION -ErrorAction SilentlyContinue
        if (Test-Path $probeDir) { Remove-Item -Recurse -Force $probeDir -ErrorAction SilentlyContinue }
    }
    $summary = Format-EgressSummary $result $Phase
    Write-Host $summary
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content -Path $env:GITHUB_STEP_SUMMARY -Value $summary -Encoding utf8 }
    if (-not $result.Success) {
        throw "The runner could not connect reliably to $($n.SqlServer): $($result.Reason). Refused addresses seen: $($result.Seen -join ', '). Extra rules created: $(@($result.Rules | ForEach-Object { $_.Name }) -join ', ')."
    }
}
